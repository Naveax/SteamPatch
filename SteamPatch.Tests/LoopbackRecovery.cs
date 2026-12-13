using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DepotDownloader;

internal static class LoopbackRecovery
{
    internal static async Task Run(string root,bool permanentFailure)
    {
        string lab=Path.Combine(root,permanentFailure?"network-exhaustion":"network-recovery");
        Directory.CreateDirectory(lab);
        var expected=new byte[16384];new Random(1801).NextBytes(expected);
        var original=new byte[expected.Length];
        var path=Path.Combine(lab,"payload.bin");
        File.WriteAllBytes(path,original);
        var receipt=new PatchReceipt(7,8,9,6);
        PatchJournal.Begin(lab,receipt);
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token=timeout.Token;
        using var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        int port=((IPEndPoint)listener.LocalEndpoint).Port;
        int connections=0, failures=0;
        int count=permanentFailure?TransferRetryBudget.MaxAttempts:2;
        var server=Task.Run(async()=>{
            for(int i=0;i<count;i++)
            {
                using var peer=await listener.AcceptTcpClientAsync(token);
                using var stream=peer.GetStream();
                var request=new List<byte>();
                var one=new byte[1];
                while(request.Count<8192)
                {
                    if(await stream.ReadAsync(one,token)==0)throw new IOException("Incomplete loopback request.");
                    request.Add(one[0]);
                    if(request.Count>=4&&request.TakeLast(4).SequenceEqual(new byte[]{13,10,13,10}))break;
                }
                if(request.Count>=8192)throw new IOException("Oversized loopback request.");
                Interlocked.Increment(ref connections);
                var headers=Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {expected.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headers,token);
                bool fail=permanentFailure||i==0;
                await stream.WriteAsync(expected.AsMemory(0,fail?512:expected.Length),token);
                await stream.FlushAsync(token);
                peer.Client.Shutdown(SocketShutdown.Send);
            }
        },token);
        try
        {
            using var handler=new SocketsHttpHandler{UseProxy=false};
            using var client=new HttpClient(handler){Timeout=TimeSpan.FromSeconds(5)};
            var retry=new TransferRetryBudget();
            var writer=new ScopedChunkWriter();using var gate=new SemaphoreSlim(1);
            bool completed=false;
            while(await retry.NextAsync(token))
            {
                byte[] data;
                try{data=await client.GetByteArrayAsync($"http://127.0.0.1:{port}/payload",token);}
                catch(Exception e) when(e is HttpRequestException||e is IOException)
                {
                    failures++;
                    if(!File.ReadAllBytes(path).SequenceEqual(original)||PatchJournal.Read(lab,7,8,9)!=receipt)
                        throw new Exception("Truncated response changed payload or receipt.");
                    continue;
                }
                if(!SHA256.HashData(data).SequenceEqual(SHA256.HashData(expected)))throw new Exception("Loopback hash mismatch.");
                await writer.WriteAsync(lab,"payload.bin",expected.Length,0,data,gate,token);
                completed=true;break;
            }
            await server;
            if(connections!=count||failures!=(permanentFailure?count:1)||retry.Attempts!=count||writer.Active!=0||gate.CurrentCount!=1)
                throw new Exception("Retry, connection or writer invariant failed.");
            if(permanentFailure)
            {
                if(completed||!File.ReadAllBytes(path).SequenceEqual(original)||PatchJournal.Read(lab,7,8,9)!=receipt)
                    throw new Exception("Exhausted retry did not preserve recovery state.");
            }
            else
            {
                if(!completed||!File.ReadAllBytes(path).SequenceEqual(expected))throw new Exception("Loopback recovery failed.");
                PatchJournal.Complete(lab,7,8,9);
            }
            Console.WriteLine($"TCP_TRUNCATION_{(permanentFailure?"EXHAUSTION":"RECOVERY")}_PASS connections={connections} failures={failures}");
        }
        finally
        {
            timeout.Cancel();listener.Stop();
            try{await server;}catch(OperationCanceledException) when(token.IsCancellationRequested){}
            catch(SocketException) when(token.IsCancellationRequested){}
        }
    }
}

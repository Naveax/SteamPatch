using System.Security.Cryptography;
using DepotDownloader;

if (args.Length == 2 && args[0] == "--disk-full-probe")
{
    if(!OperatingSystem.IsLinux()&&!OperatingSystem.IsWindows())throw new Exception("Disposable Linux or Windows volume required.");
    string lab=Path.GetFullPath(args[1]);
    LowSpacePatch.GuardMetadata(lab);
    if(!File.Exists(Path.Combine(lab,".steampatch-diskfull-fixture")))throw new Exception("Missing disposable volume marker.");
    // Independent bounded test volume, never a nearly full host volume.
    if(Directory.EnumerateFileSystemEntries(lab).Any(p=>Path.GetFileName(p)!=".steampatch-diskfull-fixture"&&
        !(OperatingSystem.IsLinux()&&Path.GetFileName(p)=="lost+found"&&Directory.Exists(p))))
        throw new Exception("Nonempty disposable volume.");
    if(OperatingSystem.IsWindows())
    {
        if(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true"||
           Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted")
            throw new Exception("Hosted Windows disk probe required.");
        var drive=new DriveInfo(Path.GetPathRoot(lab));
        if(drive.VolumeLabel!="STEAMPATCHLAB"||drive.DriveFormat!="NTFS"||drive.TotalSize>128L*1024*1024||
           drive.TotalSize<64L*1024*1024)throw new Exception("Disposable NTFS volume identity differs.");
    }
    else
    {
        var mounted=DriveInfo.GetDrives().Where(d=>Path.TrimEndingDirectorySeparator(d.Name)==Path.TrimEndingDirectorySeparator(lab)).ToArray();
        if(mounted.Length!=1||mounted[0].DriveFormat!="ext4"||mounted[0].TotalSize>128L*1024*1024||
           mounted[0].TotalSize<64L*1024*1024)throw new Exception("Disposable ext4 mount identity differs.");
    }
    var vol=DiskBudget.Query(lab);
    if(vol.FreeBytes>128L*1024*1024 || vol.FreeBytes<16L*1024*1024)
        throw new Exception("Unexpected disposable filesystem free space.");
    const int size=8*1024*1024;
    var data=new byte[size];new Random(15015).NextBytes(data);
    var block=new LowSpacePatch.Block(0,size,SHA1.HashData(data));
    var receipt=new PatchReceipt(7,8,9,6);
    string payload=Path.Combine(lab,"payload.bin"), filler=Path.Combine(lab,"filler.bin");
    using(var f=File.Open(payload,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None)){}
    if(OperatingSystem.IsWindows())
    {
        using var sparse=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fsutil")
        {UseShellExecute=false,ArgumentList={"sparse","setflag",payload}});
        sparse.WaitForExit();
        if(sparse.ExitCode!=0||(File.GetAttributes(payload)&FileAttributes.SparseFile)==0)
            throw new Exception("Unable to set disposable sparse flag.");
    }
    using(var f=File.Open(payload,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
    {
        f.SetLength(size);f.Flush(true);
        if(DiskBudget.Allocated(f) is not long allocated||allocated>=size)
            throw new Exception("Sparse growth probe must not already own all blocks.");
    }
    // Preallocated payloads are independent of the sparse growth probe.
    string denseA=Path.Combine(lab,"dense-a.bin"),denseB=Path.Combine(lab,"dense-b.bin");
    byte[] priorA=new byte[size],priorB=new byte[size];
    new Random(15017).NextBytes(priorA);new Random(15018).NextBytes(priorB);
    foreach(var item in new[]{(denseA,priorA),(denseB,priorB)})
    {
        using var f=File.Open(item.Item1,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        f.Write(item.Item2);f.Flush(true);
        if(DiskBudget.Allocated(f) is not long allocated||allocated<size)throw new Exception("Dense file not allocated.");
    }
    PatchJournal.Begin(lab,receipt);
    using(var f=File.Open(filler,FileMode.CreateNew,FileAccess.Write,FileShare.None))
    {
        byte[] chunk=new byte[1024*1024];new Random(15016).NextBytes(chunk);
        for(int i=0;DiskBudget.Query(lab).FreeBytes>3L*1024*1024;i++)
        {
            if(i>=128)throw new Exception("Disposable filler limit reached.");
            f.Write(chunk);f.Flush(true);
        }
    }
    long remaining=DiskBudget.Query(lab).FreeBytes;
    if(remaining>=size||remaining<0)throw new Exception("Volume was not constrained.");
    var writer=new ScopedChunkWriter();using var gate=new SemaphoreSlim(1);
    long beforeOverwrite=DiskBudget.Query(lab).FreeBytes;
    // Each overwrite is larger than the remaining physical filesystem space.
    await writer.WriteAsync(lab,"dense-a.bin",size,0,priorB,gate,default);
    await writer.WriteAsync(lab,"dense-b.bin",size,0,priorA,gate,default);
    foreach(var item in new[]{(denseA,priorB),(denseB,priorA)})
    {
        using var f=File.Open(item.Item1,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(f.Length!=size||!SHA256.HashData(f).AsSpan().SequenceEqual(SHA256.HashData(item.Item2)))
            throw new Exception("Dense in-place overwrite differs.");
    }
    long afterOverwrite=DiskBudget.Query(lab).FreeBytes;
    if(beforeOverwrite>=size||afterOverwrite>=size||writer.Active!=0||gate.CurrentCount!=1||
        PatchJournal.Read(lab,7,8,9)!=receipt)
        throw new Exception("Constrained overwrite evidence differs.");
    Console.WriteLine($"REAL_LOWSPACE_DENSE_OVERWRITE_PASS files=2 bytes={2L*size} freeBefore={beforeOverwrite} freeAfter={afterOverwrite}");
    bool denied=false;
    try{await writer.WriteAsync(lab,"payload.bin",size,0,data,gate,default);}
    catch(IOException ex) when(OperatingSystem.IsWindows()?
        (ex.HResult&0xFFFF) is 39 or 112:
        ex.Message.Contains("No space left on device",StringComparison.OrdinalIgnoreCase))
    {denied=true;Console.WriteLine("KERNEL_ENOSPC_OBSERVED "+ex.Message);}
    if(!denied||writer.Active!=0||gate.CurrentCount!=1||PatchJournal.Read(lab,7,8,9)!=receipt)
        throw new Exception("Disk-full failure did not preserve recovery state.");
    File.Delete(filler);
    await writer.WriteAsync(lab,"payload.bin",size,0,data,gate,default);
    using(var f=File.Open(payload,FileMode.Open,FileAccess.Read,FileShare.Read))
        if(!LowSpacePatch.Matches(f,block,0))throw new Exception("Disk-full recovery verification failed.");
    foreach(var item in new[]{(denseA,priorB),(denseB,priorA)})
    {
        using var f=File.Open(item.Item1,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(!SHA256.HashData(f).AsSpan().SequenceEqual(SHA256.HashData(item.Item2)))
            throw new Exception("Recovered sparse write changed adjacent payload.");
    }
    PatchJournal.Complete(lab,7,8,9);
    if(writer.Active!=0 || PatchJournal.Read(lab,7,8,9)!=null)throw new Exception("Disk-full completion failed.");
    Console.WriteLine($"REAL_ENOSPC_RECOVERY_PASS remainingBefore={remaining} bytes={size}");
    return;
}


if (args.Length == 2 && args[0] == "--sparse-offset-probe")
{
    const long gib=1024L*1024*1024;
    const int block=1024*1024;
    var path=Path.GetFullPath(args[1]);var dir=Path.GetDirectoryName(path);var name=Path.GetFileName(path);
    if((File.GetAttributes(path)&FileAttributes.SparseFile)==0)throw new Exception("Sparse flag required before length allocation");
    var writer=new ScopedChunkWriter();using var gate=new SemaphoreSlim(1);
    var data=new byte[block];new Random(2901).NextBytes(data);
    var hash=SHA1.HashData(data);
    foreach(long length in new[]{500*gib,1024*gib})
    {
        using(var f=File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None)){f.SetLength(length);f.Flush(true);}
        var offsets=new[]{0L,4*gib+block,length-block};
        foreach(long offset in offsets)
            await writer.WriteAsync(dir,name,length,offset,data,gate,default);
        using(var f=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if(f.Length!=length)throw new Exception("64-bit length mismatch");
            foreach(long offset in offsets)
                if(!LowSpacePatch.Matches(f,new(offset,block,hash),offset))throw new Exception("64-bit offset verification failed");
        }
        if(writer.Active!=0)throw new Exception("Leaked sparse handle");
        Console.WriteLine($"SPARSE_OFFSET_PASS length={length} verifiedOffsets={offsets.Length} writtenBytes={(long)offsets.Length*block} peakHandles={writer.Peak}");
    }
    return;
}
if (args.Length == 2 && args[0] == "--large-sparse")
{
    const int block = 4 * 1024 * 1024;
    const long length = 300L * 1024 * 1024 * 1024;
    var zero = new byte[block];
    var sha = SHA1.HashData(zero);
    var old = Enumerable.Range(0, checked((int)(length / block))).Select(i => new LowSpacePatch.Block((long)i * block, block, sha)).ToArray();
    var target = old.ToArray();
    int last = target.Length - 1;
    byte[] changed = new byte[block]; new Random(891).NextBytes(changed);
    target[last] = target[last] with { Hash = SHA1.HashData(changed) };
    var timer = System.Diagnostics.Stopwatch.StartNew();
    using var f = File.Open(args[1], FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    if ((File.GetAttributes(args[1]) & FileAttributes.SparseFile) == 0) throw new Exception("Not a sparse file");
    f.SetLength(length);
    Console.WriteLine($"SPARSE_SCAN_BEGIN length={f.Length}");
    var missing = LowSpacePatch.Prepare(f, length, target, old, default);
    if (!missing.SequenceEqual(new[]{last})) throw new Exception("Large plan mismatch");
    f.Position = target[last].Offset; f.Write(changed); f.Flush(true);
    if (!LowSpacePatch.Matches(f,target[last],target[last].Offset) || f.Length != length) throw new Exception("Large target mismatch");
    Console.WriteLine($"SPARSE_PASS length={length} changed={block} seconds={timer.Elapsed.TotalSeconds:F3}");
    return;
}
if(args.Length==2 && (args[0]=="--cross-benchmark" || args[0]=="--cross-benchmark-durable"))
{
    const int blockSize=4*1024*1024, count=64;
    var dir=args[1];
    var files=new[]{"first.bin","second.bin"};
    var sourceBlocks=new LowSpacePatch.Block[2][];
    var data=new byte[blockSize];
    for(int f=0;f<2;f++)
    {
        sourceBlocks[f]=new LowSpacePatch.Block[count];
        using var stream=File.Open(Path.Combine(dir,files[f]),FileMode.CreateNew,FileAccess.ReadWrite);
        for(int i=0;i<count;i++)
        {
            new Random(2000+f*count+i).NextBytes(data);
            sourceBlocks[f][i]=new((long)i*blockSize,blockSize,SHA1.HashData(data));stream.Write(data);
        }
        stream.Flush(true);
    }
    long size=(long)count*blockSize;
    var targets=new[]{new GlobalPatch.Target(files[0],size,sourceBlocks[1]),new GlobalPatch.Target(files[1],size,sourceBlocks[0])};
    long baselineMissing=0;
    // V0.4 cannot reuse across two files that both survive and are rewritten.
    for(int f=0;f<2;f++)
    {
        using var stream=File.Open(Path.Combine(dir,files[f]),FileMode.Open,FileAccess.Read);
        foreach(var b in targets[f].Blocks)if(!LowSpacePatch.Matches(stream,b,b.Offset))baselineMissing+=b.Length;
    }
    var watch=System.Diagnostics.Stopwatch.StartNew();
    var diskCache=args[0]=="--cross-benchmark-durable"?new DurableStash(dir,[new(7,8,9,6)],8*1024*1024):null;
    var result=GlobalPatch.Apply(dir,targets,sourceBlocks.SelectMany((arr,i)=>arr.Select(b=>new CrossFileIndex.Source(files[i],b))),default,durable:diskCache);
    double moveSeconds=watch.Elapsed.TotalSeconds;
    long missing=0;
    foreach(var t in targets)
    {
        using var stream=File.Open(Path.Combine(dir,t.Name),FileMode.Open,FileAccess.ReadWrite);
        foreach(int i in LowSpacePatch.Prepare(stream,t.Length,t.Blocks,[],default))missing+=t.Blocks[i].Length;
    }
    if(baselineMissing!=2*size || missing!=0 || result.MovedBytes!=2*size || result.PeakStash>8*1024*1024)throw new Exception("Benchmark mismatch");
    if(diskCache!=null){if(result.PeakDurableBytes!=blockSize||diskCache.Bytes!=0)throw new Exception("Disk benchmark stash mismatch");diskCache.Complete();}
    Console.WriteLine($"CROSS_BENCH_PASS baselineNetworkBytes={baselineMissing} globalNetworkBytes={missing} movedBytes={result.MovedBytes} cycles={result.Cycles} peakStash={result.PeakStash} peakDurable={result.PeakDurableBytes} moveSeconds={moveSeconds:F3} verifiedSeconds={watch.Elapsed.TotalSeconds:F3} peakWorkingSet={System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64}");
    return;
}
if (args.Length == 2 && (args[0] == "--physical-50g" || args[0] == "--physical-100g"))
{
    const int size=4*1024*1024;
    int count=args[0]=="--physical-100g"?25600:12800;
    const int changeCount=512;
    long length=(long)size*count;
    var timer=System.Diagnostics.Stopwatch.StartNew();
    var block=new byte[size];new Random(777).NextBytes(block);
    var digest=SHA1.HashData(block);
    using var f=new FileStream(args[1],FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1024*1024);
    for(int i=0;i<count;i++)f.Write(block);
    f.Flush(true);
    if((File.GetAttributes(args[1]) & (FileAttributes.SparseFile | FileAttributes.Compressed))!=0)throw new Exception("Not a dense fixture");
    Console.WriteLine($"DENSE_CREATED bytes={f.Length} seconds={timer.Elapsed.TotalSeconds:F3}");
    var original=Enumerable.Range(0,count).Select(i=>new LowSpacePatch.Block((long)i*size,size,digest)).ToArray();
    var target=original.ToArray();
    var expected=Enumerable.Range(0,changeCount).Select(i=>i*(count/changeCount)).ToArray();
    foreach(int i in expected){new Random(9000+i).NextBytes(block);target[i]=target[i] with{Hash=SHA1.HashData(block)};}
    timer.Restart();
    var missing=LowSpacePatch.Prepare(f,length,target,original,default);
    if(!missing.SequenceEqual(expected))throw new Exception("Dense50 plan mismatch");
    Console.WriteLine($"DENSE_PLANNED chunks={missing.Count} bytes={(long)missing.Count*size} seconds={timer.Elapsed.TotalSeconds:F3}");
    foreach(int i in missing){new Random(9000+i).NextBytes(block);f.Position=target[i].Offset;f.Write(block);}
    f.Flush(true);
    if(LowSpacePatch.Prepare(f,length,target,[],default).Count!=0 || f.Length!=length)throw new Exception("Dense50 full revalidation");
    var proc=System.Diagnostics.Process.GetCurrentProcess();
    Console.WriteLine($"DENSE_PASS bytes={length} changed={(long)size*changeCount} seconds={timer.Elapsed.TotalSeconds:F3} peakWorkingSet={proc.PeakWorkingSet64} cpuSeconds={proc.TotalProcessorTime.TotalSeconds:F3}");
    return;
}
if (args.Length == 2 && args[0] == "--physical-10g")
{
    const int size=4*1024*1024;
    const int count=2560;
    var timer=System.Diagnostics.Stopwatch.StartNew();
    var block=new byte[size]; new Random(391).NextBytes(block);
    var digest=SHA1.HashData(block);
    var changed=new byte[size];new Random(392).NextBytes(changed);
    using var f=new FileStream(args[1],FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1024*1024);
    for(int i=0;i<count;i++)f.Write(block);
    f.Flush(true);
    if((File.GetAttributes(args[1]) & (FileAttributes.SparseFile | FileAttributes.Compressed))!=0)throw new Exception("Not a dense fixture");
    Console.WriteLine($"DENSE_CREATED bytes={f.Length} seconds={timer.Elapsed.TotalSeconds:F3}");
    timer.Restart();
    var source=Enumerable.Range(0,count).Select(i=>new LowSpacePatch.Block((long)i*size,size,digest)).ToArray();
    var target=source.ToArray(); target[1000]=target[1000] with {Hash=SHA1.HashData(changed)};
    var missing=LowSpacePatch.Prepare(f,(long)size*count,target,source,default);
    if(!missing.SequenceEqual(new[]{1000}))throw new Exception("dense plan mismatch");
    f.Position=target[1000].Offset;f.Write(changed);f.Flush(true);
    if(LowSpacePatch.Prepare(f,(long)size*count,target,[],default).Count!=0)throw new Exception("dense full revalidation");
    Console.WriteLine($"DENSE_PASS bytes={f.Length} changed={size} seconds={timer.Elapsed.TotalSeconds:F3}");
    return;
}
if(args.Length==2 && args[0]=="--single-cycle-benchmark")
{
    var dir=args[1];const int size=4*1024*1024,count=64;
    var data=new byte[size];var original=new LowSpacePatch.Block[count];
    for(int i=0;i<count;i++)
    {
        new Random(18000+i).NextBytes(data);
        original[i]=new((long)i*size,size,SHA1.HashData(data));
    }
    var target=original.Reverse().Select((b,i)=>b with {Offset=(long)i*size}).ToArray();
    foreach(bool durable in new[]{false,true})
    {
        var path=Path.Combine(dir,durable?"durable.bin":"volatile.bin");
        using(var f=File.Open(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
        {
            for(int i=0;i<count;i++){new Random(18000+i).NextBytes(data);f.Write(data);}
            f.Flush(true);
            if((File.GetAttributes(path)&(FileAttributes.SparseFile|FileAttributes.Compressed))!=0)throw new Exception("Non-dense fixture");
            var cache=durable?new DurableStash(dir,[new(7,8,9,6)],8*1024*1024):null;
            var watch=System.Diagnostics.Stopwatch.StartNew();
            var missing=LowSpacePatch.Prepare(f,(long)size*count,target,original,default,cache);
            var patch=watch.Elapsed.TotalSeconds;
            if(missing.Count!=0||LowSpacePatch.Prepare(f,(long)size*count,target,[],default,cache).Count!=0)throw new Exception("Cycle benchmark verification");
            if(cache!=null&&(cache.PeakBytes>8*1024*1024||cache.PeakBytes==0||cache.Bytes!=0))throw new Exception("Cycle stash accounting");
            Console.WriteLine($"SINGLE_CYCLE_BENCH_PASS mode={(durable?"durable":"volatile")} bytes={f.Length} missing={missing.Count} peakDisk={cache?.PeakBytes??0} patchSeconds={patch:F3} verifiedSeconds={watch.Elapsed.TotalSeconds:F3}");
            cache?.Complete();
        }
        File.Delete(path);
    }
    return;
}
if(args.Length==2 && args[0]=="--single-disk-crash-worker")
{
    var dir=args[1];var a=new byte[4096];var b=new byte[4096];
    new Random(345).NextBytes(a);new Random(346).NextBytes(b);
    var aa=new LowSpacePatch.Block(0,a.Length,SHA1.HashData(a));var bb=new LowSpacePatch.Block(4096,b.Length,SHA1.HashData(b));
    var receipt=new PatchReceipt(7,8,9,6);
    PatchJournal.Begin(dir,receipt);
    var disk=new DurableStash(dir,[receipt],8192);
    using var f=File.Open(Path.Combine(dir,"payload.bin"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
    LowSpacePatch.Prepare(f,8192,[bb with {Offset=0},aa with {Offset=4096}],[aa,bb],default,disk,count=>{
        if(count==1){Console.WriteLine("SINGLE_DISK_CRASH_READY");Console.Out.Flush();Thread.Sleep(Timeout.Infinite);}
    });
    throw new Exception("Expected process kill");
}
if(args.Length==2 && args[0]=="--global-disk-crash-worker")
{
    var dir=args[1];var a=new byte[4096];var b=new byte[4096];
    new Random(345).NextBytes(a);new Random(346).NextBytes(b);
    var aa=new LowSpacePatch.Block(0,a.Length,SHA1.HashData(a));var bb=new LowSpacePatch.Block(0,b.Length,SHA1.HashData(b));
    var receipt=new PatchReceipt(7,8,9,6);
    PatchJournal.Begin(dir,receipt);
    var disk=new DurableStash(dir,[receipt],8192);
    GlobalPatch.Apply(dir,[new("a.bin",4096,[bb]),new("b.bin",4096,[aa])],
        [new("a.bin",aa),new("b.bin",bb)],default,8192,count=>{
            if(count==1){Console.WriteLine("DISK_STASH_CRASH_READY");Console.Out.Flush();Thread.Sleep(Timeout.Infinite);}
        },disk);
    throw new Exception("Expected process kill");
}
if(args.Length==2 && args[0]=="--global-crash-worker")
{
    var dir=args[1];var a=new byte[4096];var b=new byte[4096];
    new Random(345).NextBytes(a);new Random(346).NextBytes(b);
    var aa=new LowSpacePatch.Block(0,a.Length,SHA1.HashData(a));var bb=new LowSpacePatch.Block(0,b.Length,SHA1.HashData(b));
    PatchJournal.Begin(dir,new(7,8,9,6));
    GlobalPatch.Apply(dir,[new("a.bin",4096,[bb]),new("b.bin",4096,[aa])],
        [new("a.bin",aa),new("b.bin",bb)],default,8192, count=>{
            if(count==1){Console.WriteLine("GLOBAL_DURABLE_WRITE_READY");Console.Out.Flush();Thread.Sleep(Timeout.Infinite);}
        });
    throw new Exception("Expected process kill");
}
if (args.Length == 3 && args[0] == "--crash-worker")
{
    var lab = args[1];
    var phase = args[2];
    PatchJournal.Begin(lab,new PatchReceipt(7,8,9,6));
    using var f = File.Open(Path.Combine(lab,"crash.bin"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
    if (phase != "intent") { f.SetLength(8192); f.Flush(true); }
    if (phase == "partial") { f.Position=2048; f.Write(new byte[111]); f.Flush(true); }
    Console.WriteLine("CRASH_POINT_READY"); Console.Out.Flush();
    System.Threading.Thread.Sleep(Timeout.Infinite);
    return;
}
var rng = new Random(83921);
var root = Path.Combine(Path.GetTempPath(), "SteamPatch-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int passed = 0;
long fetched = 0, total = 0;
byte[] Bytes(int n) { var a = new byte[n]; rng.NextBytes(a); return a; }
LowSpacePatch.Block[] Manifest(byte[][] chunks)
{
    long offset = 0;
    return chunks.Select(c => { var b = new LowSpacePatch.Block(offset, c.Length, SHA1.HashData(c)); offset += c.Length; return b; }).ToArray();
}
void Check(bool condition, string name) { if (!condition) throw new Exception(name); }
void Run(byte[][] old, byte[][] next, bool corrupt = false, bool retry = false)
{
    string p = Path.Combine(root, "game.bin");
    byte[] oldBytes = old.SelectMany(x => x).ToArray(), expected = next.SelectMany(x => x).ToArray();
    File.WriteAllBytes(p, oldBytes);
    if (corrupt && oldBytes.Length > 0) { oldBytes[oldBytes.Length / 2] ^= 0x7F; File.WriteAllBytes(p, oldBytes); }
    var target = Manifest(next); var source = Manifest(old);
    using (var f = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        var missing = LowSpacePatch.Prepare(f, expected.Length, target, source, default);
        if (retry) missing = LowSpacePatch.Prepare(f, expected.Length, target, [], default);
        foreach (var i in missing) { f.Position = target[i].Offset; f.Write(next[i]); fetched += next[i].Length; }
        f.Flush(true);
        Check(f.Length == expected.Length, "length");
        Check(LowSpacePatch.Prepare(f, expected.Length, target, [], default).Count == 0, "second update");
    }
    Check(File.ReadAllBytes(p).SequenceEqual(expected), "final byte equality");
    total += expected.Length; passed++;
}
try
{
    var a = Bytes(4096); var b = Bytes(4096); var c = Bytes(4096);
    Run([a,b,c], [b,c,a]); // cycle
    Run([a,b,c], [a,b,c]); // no-op
    Run([a,b,c], [a,Bytes(4096),c]); // replacement
    Run([a,b,c], [c,a]); // shrink
    Run([a,b], [c,a,b,c]); // growth + duplicate
    Run([], [a,b]); // install
    Run([a,b], []); // empty
    Run([a,b,c], [c,b,a], true, true);
    for (int i=0; i<1000; i++)
    {
        var old = Enumerable.Range(0,rng.Next(1,40)).Select(_=>Bytes(rng.Next(1,4097))).ToArray();
        var next = old.OrderBy(_=>rng.Next()).Where(_=>rng.Next(5)!=0).ToList();
        next.Insert(rng.Next(next.Count+1),Bytes(rng.Next(1,4097)));
        if (rng.Next(2)==0) next.Insert(rng.Next(next.Count+1),old[rng.Next(old.Length)]);
        Run(old,next.ToArray(),i%11==0,i%7==0);
    }
    string p=Path.Combine(root,"invalid.bin");
    File.WriteAllBytes(p,a);
    using (var f=File.Open(p,FileMode.Open,FileAccess.ReadWrite))
    {
        bool refused=false;
        try { LowSpacePatch.Prepare(f,a.Length,[new(1,a.Length,SHA1.HashData(a))],[],default); }
        catch(InvalidDataException){refused=true;}
        Check(refused,"invalid plan rejected"); passed++;
    }
    Check(File.ReadAllBytes(p).SequenceEqual(a),"invalid plan unchanged");
    LowSpacePatch.GuardPath(root, "valid.bin");
    foreach (var path in new[] { "../escape.bin", ".DepotDownloader/config", ".steampatch-lab", Path.GetFullPath(root) })
    {
        bool refused=false;
        try { LowSpacePatch.GuardPath(root,path); } catch(InvalidDataException){refused=true;}
        Check(refused,"unsafe path rejected"); passed++;
    }
    // Real on-disk 256 MiB file; a 2 MiB payload changes in place.
    const int size=1024*1024;
    var large=Enumerable.Range(0,256).Select(_=>Bytes(size)).ToArray();
    var largeTarget=large.ToArray();
    largeTarget[20]=Bytes(size); largeTarget[200]=Bytes(size);
    var largePath=Path.Combine(root,"large.bin");
    using (var f=File.Open(largePath,FileMode.Create,FileAccess.ReadWrite))
        foreach(var block in large) f.Write(block);
    var largeOld=Manifest(large); var largeNew=Manifest(largeTarget);
    var watch=System.Diagnostics.Stopwatch.StartNew();
    using(var f=File.Open(largePath,FileMode.Open,FileAccess.ReadWrite))
    {
        var miss=LowSpacePatch.Prepare(f,256L*size,largeNew,largeOld,default);
        Check(miss.SequenceEqual(new[]{20,200}),"2 MiB download plan");
        foreach(var i in miss){f.Position=largeNew[i].Offset; f.Write(largeTarget[i]);}
        f.Flush(true);
        Check(LowSpacePatch.Prepare(f,256L*size,largeNew,[],default).Count==0,"large final verification");
        Check(f.Length==256L*size,"large file size");
    }
    Check(Directory.EnumerateFiles(root).Count()==3,"no extra staging files");
    passed++;
    Console.WriteLine($"256 MiB disk test: 2 MiB fetched; 254 MiB reused; {watch.Elapsed.TotalSeconds:F3}s including second full verification; no staging file");
    var journal = Path.Combine(root,"journal");
    Directory.CreateDirectory(journal);
    var receipt = new PatchReceipt(100,200,300,299);
    PatchJournal.Begin(journal,receipt);
    Check(PatchJournal.Read(journal,100,200,300)==receipt,"journal durable read"); passed++;
    PatchJournal.Begin(journal,receipt);
    Check(Directory.GetFiles(journal).Length==1,"idempotent begin"); passed++;
    bool wrong=false;
    try { PatchJournal.Read(journal,100,200,301); } catch(InvalidDataException){wrong=true;}
    Check(wrong,"wrong manifest refused"); passed++;
    PatchJournal.Complete(journal,100,200,300);
    Check(PatchJournal.Read(journal,100,200,300)==null,"journal complete"); passed++;
    File.WriteAllText(Path.Combine(journal,"pending-200.json"),"{");
    bool malformed=false;
    try { PatchJournal.Read(journal,100,200,300); } catch(System.Text.Json.JsonException){malformed=true;}
    Check(malformed,"corrupt journal refused"); passed++;
    File.WriteAllBytes(Path.Combine(root,"old-source.bin"),a);
    var sourceBlock = new LowSpacePatch.Block(0,a.Length,SHA1.HashData(a));
    var index = new CrossFileIndex(root,[new("old-source.bin",sourceBlock)]);
    Check(index.TryRead(sourceBlock).SequenceEqual(a),"cross-file reuse"); passed++;
    File.WriteAllBytes(Path.Combine(root,"old-source.bin"),b);
    Check(index.TryRead(sourceBlock)==null,"corrupt cross-file source rejected"); passed++;
    Check(index.TryRead(new(0,b.Length,SHA1.HashData(b)))==null,"unknown cross-file source"); passed++;
    var invalidIndex=new CrossFileIndex(root,[new("old-source.bin",new(-1,a.Length,sourceBlock.Hash)),
        new("old-source.bin",new(0,0,sourceBlock.Hash)),new("old-source.bin",new(0,a.Length,null)),
        new("old-source.bin",new(long.MaxValue,a.Length,sourceBlock.Hash))]);
    Check(invalidIndex.TryRead(sourceBlock)==null,"malformed donors ignored");passed++;
    Check(index.TryRead(new(0,0,null))==null,"malformed cross-file target ignored");passed++;
    Check(LowSpacePatch.RequiredGrowth(100,120)==20,"growth"); passed++;
    Check(LowSpacePatch.RequiredGrowth(120,100)==0,"shrink"); passed++;
    Check(LowSpacePatch.RequiredGrowth(100,100,true)==100,"sparse conservative growth"); passed++;
    Check(LowSpacePatch.RequiredGrowth(0,300L*1024*1024*1024)==300L*1024*1024*1024,"64-bit growth"); passed++;
    foreach(var phase in new[]{"intent","resize","partial"})
    {
        var lab=Path.Combine(root,"crash-"+phase); Directory.CreateDirectory(lab);
        var path=Path.Combine(lab,"crash.bin");
        var original=new[]{Bytes(4096)};
        var desired=new[]{Bytes(4096),Bytes(4096)};
        File.WriteAllBytes(path,original[0]);
        var start=new System.Diagnostics.ProcessStartInfo("dotnet"){UseShellExecute=false,RedirectStandardOutput=true};
        foreach(var arg in new[]{typeof(Program).Assembly.Location,"--crash-worker",lab,phase}) start.ArgumentList.Add(arg);
        using var child=System.Diagnostics.Process.Start(start);
        try
        {
            var ready=child.StandardOutput.ReadLineAsync();
            Check(ready.Wait(TimeSpan.FromSeconds(15)) && ready.Result=="CRASH_POINT_READY","child reached crash point");
            child.Kill(true); Check(child.WaitForExit(15000),"child terminated");
        }
        finally { if(!child.HasExited){child.Kill(true);child.WaitForExit();} }
        Check(PatchJournal.Read(lab,7,8,9)!=null,"intent retained after process kill");
        using(var f=File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            var target=Manifest(desired);
            foreach(var i in LowSpacePatch.Prepare(f,8192,target,Manifest(original),default))
            {f.Position=target[i].Offset;f.Write(desired[i]);}
            f.Flush(true);
            Check(LowSpacePatch.Prepare(f,8192,target,[],default).Count==0,"recovered target");
        }
        Check(File.ReadAllBytes(path).SequenceEqual(desired.SelectMany(x=>x)),"crash final bytes");
        PatchJournal.Complete(lab,7,8,9);
        Check(PatchJournal.Read(lab,7,8,9)==null,"crash journal cleared");
        Console.WriteLine("PROCESS_KILL_RECOVERY_PASS "+phase); passed++;
    }
    if(OperatingSystem.IsWindows())
    {
        foreach(var path in new[]{"NUL.txt","folder/COM1.txt","alias. ","folder/LPT9","x:stream"})
        {
            bool refused=false;
            try{LowSpacePatch.GuardPath(root,path);}catch(InvalidDataException){refused=true;}
            Check(refused,"Windows alias rejected "+path); passed++;
        }
        var victim=Path.Combine(root,"victim.bin"); var link=Path.Combine(root,"alias.bin");
        File.WriteAllBytes(victim,a);
        var start=new System.Diagnostics.ProcessStartInfo("cmd.exe"){UseShellExecute=false,RedirectStandardOutput=true};
        foreach(var arg in new[]{"/d","/c","mklink","/H",link,victim})start.ArgumentList.Add(arg);
        using(var child=System.Diagnostics.Process.Start(start)){child.WaitForExit();Check(child.ExitCode==0,"hardlink fixture");}
        using(var f=File.Open(link,FileMode.Open,FileAccess.ReadWrite))
        {
            bool denied=false;
            try{LowSpacePatch.Prepare(f,b.Length,Manifest([b]),[],default);}catch(IOException){denied=true;}
            Check(denied,"hardlink denied"); passed++;
        }
        Check(File.ReadAllBytes(victim).SequenceEqual(a),"hardlink original unchanged");
        Console.WriteLine("WINDOWS_HARDLINK_DENIAL_PASS");
    }
    if(OperatingSystem.IsWindows())
    {
        var secret=Bytes(128);
        var cipher=CredentialProtection.Protect(secret);
        Check(!cipher.SequenceEqual(secret) && CredentialProtection.Unprotect(cipher).SequenceEqual(secret),"DPAPI roundtrip"); passed++;
        cipher[cipher.Length/2]^=255;
        bool denied=false;
        try{CredentialProtection.Unprotect(cipher);}catch(CryptographicException){denied=true;}
        Check(denied,"DPAPI tamper denial"); passed++;
        Console.WriteLine("DPAPI_ROUNDTRIP_TAMPER_PASS");
    }
    else
    {
        bool denied=false;
        try{CredentialProtection.Protect(Bytes(128));}catch(PlatformNotSupportedException){denied=true;}
        Check(denied,"no plaintext fallback"); passed++;
    }
    if(OperatingSystem.IsLinux())
    {
        var victim=Path.Combine(root,"linux-victim.bin"); var link=Path.Combine(root,"linux-alias.bin");
        File.WriteAllBytes(victim,a);
        var start=new System.Diagnostics.ProcessStartInfo("ln"){UseShellExecute=false};
        start.ArgumentList.Add(victim);start.ArgumentList.Add(link);
        using(var child=System.Diagnostics.Process.Start(start)){child.WaitForExit();Check(child.ExitCode==0,"Linux hardlink fixture");}
        using(var f=File.Open(link,FileMode.Open,FileAccess.ReadWrite))
        {
            bool denied=false;
            try{LowSpacePatch.Prepare(f,b.Length,Manifest([b]),[],default);}catch(IOException){denied=true;}
            Check(denied,"Linux hardlink denied"); passed++;
        }
        Check(File.ReadAllBytes(victim).SequenceEqual(a),"Linux hardlink original unchanged");
        Console.WriteLine("LINUX_HARDLINK_DENIAL_PASS");
    }
    foreach(var blocks in new LowSpacePatch.Block[][] {
        [new(0,LowSpacePatch.MaxBlockBytes+1,new byte[20])],
        [new(0,10,null)],
        [new(0,10,new byte[19])],
        [new(1,10,new byte[20])],
        [new(0,10,new byte[20]),new(5,10,new byte[20])],
        [new(0,0,new byte[20])]
    })
    {
        bool refused=false;
        try{LowSpacePatch.ValidateBlocks(10,blocks);}catch(InvalidDataException){refused=true;}
        Check(refused,"invalid coverage rejected"); passed++;
    }
    LowSpacePatch.ValidateBlocks(0,[]); passed++;
    Console.WriteLine("BLOCK_BOUNDS_PASS");
    var setLab=Path.Combine(root,"set-lab");Directory.CreateDirectory(setLab);
    var one=new PatchReceipt(10,20,30,29);var two=new PatchReceipt(10,21,31,28);
    PatchJournal.Begin(setLab,one);PatchJournal.Begin(setLab,two);
    PatchJournal.RequireCompatibleSet(setLab,[one,two]);passed++;
    foreach(var set in new PatchReceipt[][]{[one],[one,two with {Target=32}],[one,two with {App=11}],[]})
    {
        bool denied=false;
        try{PatchJournal.RequireCompatibleSet(setLab,set);}catch(InvalidDataException){denied=true;}
        Check(denied,"incompatible pending set");passed++;
    }
    Check(PatchJournal.Read(setLab,10,20,30)==one && PatchJournal.Read(setLab,10,21,31)==two,"pending set unchanged");
    Console.WriteLine("PENDING_SET_GUARD_PASS");
    if(OperatingSystem.IsWindows())
    {
        var junction=Path.Combine(root,"junction");var target=Path.Combine(root,"junction-target");
        Directory.CreateDirectory(target);File.WriteAllBytes(Path.Combine(target,"payload.bin"),a);
        var start=new System.Diagnostics.ProcessStartInfo("cmd.exe"){UseShellExecute=false,RedirectStandardOutput=true};
        foreach(var arg in new[]{"/d","/c","mklink","/J",junction,target})start.ArgumentList.Add(arg);
        using(var child=System.Diagnostics.Process.Start(start)){child.WaitForExit();Check(child.ExitCode==0,"junction fixture");}
        try
        {
            bool denied=false;
            try{LowSpacePatch.GuardPath(root,"junction/payload.bin");}catch(InvalidDataException){denied=true;}
            Check(denied,"junction denied");passed++;
        }finally{Directory.Delete(junction);}
        Check(File.ReadAllBytes(Path.Combine(target,"payload.bin")).SequenceEqual(a),"junction victim unchanged");
        Console.WriteLine("JUNCTION_DENIAL_PASS");
    }
    else if(OperatingSystem.IsLinux())
    {
        var victim=Path.Combine(root,"symlink-target");File.WriteAllBytes(victim,a);
        var alias=Path.Combine(root,"symlink-alias");File.CreateSymbolicLink(alias,victim);
        bool denied=false;
        try{LowSpacePatch.GuardPath(root,"symlink-alias");}catch(InvalidDataException){denied=true;}
        Check(denied,"symlink denied");passed++;
        File.Delete(alias);
        Check(File.ReadAllBytes(victim).SequenceEqual(a),"symlink victim unchanged");
        Console.WriteLine("SYMLINK_DENIAL_PASS");
    }
    var globalRoot=Path.Combine(root,"global");Directory.CreateDirectory(globalRoot);
    var fileNames=new[]{"a.bin","b.bin","c.bin","d.bin"};
    void GlobalCase(byte[][][] old,byte[][][] desired,int limit,bool expectNoFetch,bool corrupt=false,bool repeat=false)
    {
        for(int i=0;i<old.Length;i++)File.WriteAllBytes(Path.Combine(globalRoot,fileNames[i]),old[i].SelectMany(x=>x).ToArray());
        var sources=old.SelectMany((arr,i)=>Manifest(arr).Select(b=>new CrossFileIndex.Source(fileNames[i],b))).ToArray();
        var targets=desired.Select((arr,i)=>new GlobalPatch.Target(fileNames[i],arr.Sum(x=>(long)x.Length),Manifest(arr))).ToArray();
        if(corrupt && old[0].Length>0){using var f=File.OpenWrite(Path.Combine(globalRoot,fileNames[0]));f.WriteByte((byte)(old[0][0][0]^255));}
        var result=GlobalPatch.Apply(globalRoot,targets,sources,default,limit);
        Check(result.PeakStash<=limit,"global stash bound");
        if(repeat)GlobalPatch.Apply(globalRoot,targets,sources,default,limit);
        int fetches=0;
        for(int i=0;i<desired.Length;i++)
        {
            var t=targets[i];
            using(var f=File.Open(Path.Combine(globalRoot,t.Name),FileMode.OpenOrCreate,FileAccess.ReadWrite))
            {
                // Existing per-file fallback is exactly the path used by ContentDownloader.
                var miss=LowSpacePatch.Prepare(f,t.Length,t.Blocks,Manifest(old[i]),default);
                fetches+=miss.Count;
                foreach(int j in miss){f.Position=t.Blocks[j].Offset;f.Write(desired[i][j]);}
                f.Flush(true);
            }
            Check(File.ReadAllBytes(Path.Combine(globalRoot,t.Name)).SequenceEqual(desired[i].SelectMany(x=>x)),"global final bytes");
        }
        if(expectNoFetch)Check(fetches==0,"global must reuse all blocks");
        passed++;
    }
    var ga=Bytes(4096);var gb=Bytes(4096);var gc=Bytes(3072);var gd=Bytes(1536);
    GlobalCase([[ga],[gb]],[[gb],[ga]],8192,true);
    GlobalCase([[ga],[gb],[gc]],[[gb],[gc],[ga]],8192,true);
    GlobalCase([[ga,gb],[gc,gd]],[[gd,ga],[gb,gc]],8192,true);
    GlobalCase([[ga],[gb]],[[gb],[ga]],0,false);
    GlobalCase([[ga],[gb]],[[gb],[ga]],8192,false,true);
    GlobalCase([[ga],[gb]],[[gb],[ga]],8192,true,false,true);
    for(int round=0;round<250;round++)
    {
        var old=Enumerable.Range(0,4).Select(_=>Enumerable.Range(0,rng.Next(2,12)).Select(_=>Bytes(rng.Next(32,2049))).ToArray()).ToArray();
        var mixed=old.SelectMany(x=>x).OrderBy(_=>rng.Next()).ToArray();
        var desired=Enumerable.Range(0,4).Select(i=>mixed.Where((_,j)=>j%4==i).ToArray()).ToArray();
        bool limited=round%5==0, broken=round%7==0;
        GlobalCase(old,desired,limited?0:8*1024*1024,!limited&&!broken,broken,round%11==0);
    }
    // Reject duplicate targets and cancellation before mutation.
    File.WriteAllBytes(Path.Combine(globalRoot,"a.bin"),ga);
    var gt=new GlobalPatch.Target("a.bin",ga.Length,Manifest([ga]));
    bool dup=false;
    try{GlobalPatch.Apply(globalRoot,[gt,gt],[],default);}catch(InvalidDataException){dup=true;}
    Check(dup&&File.ReadAllBytes(Path.Combine(globalRoot,"a.bin")).SequenceEqual(ga),"duplicate global target rejected");passed++;
    using(var cancel=new CancellationTokenSource())
    {
        cancel.Cancel();bool denied=false;
        try{GlobalPatch.Apply(globalRoot,[gt],[],cancel.Token);}catch(OperationCanceledException){denied=true;}
        Check(denied&&File.ReadAllBytes(Path.Combine(globalRoot,"a.bin")).SequenceEqual(ga),"cancel before global mutation");passed++;
    }
    Console.WriteLine("GLOBAL_CROSS_FILE_PASS 258 cases");
    var crashGlobal=Path.Combine(root,"global-crash");Directory.CreateDirectory(crashGlobal);
    var cga=new byte[4096];var cgb=new byte[4096];new Random(345).NextBytes(cga);new Random(346).NextBytes(cgb);
    File.WriteAllBytes(Path.Combine(crashGlobal,"a.bin"),cga);File.WriteAllBytes(Path.Combine(crashGlobal,"b.bin"),cgb);
    var cgStart=new System.Diagnostics.ProcessStartInfo("dotnet"){UseShellExecute=false,RedirectStandardOutput=true};
    foreach(var arg in new[]{typeof(Program).Assembly.Location,"--global-crash-worker",crashGlobal})cgStart.ArgumentList.Add(arg);
    using(var child=System.Diagnostics.Process.Start(cgStart))
    {
        try
        {
            var ready=child.StandardOutput.ReadLineAsync();
            Check(ready.Wait(TimeSpan.FromSeconds(15))&&ready.Result=="GLOBAL_DURABLE_WRITE_READY","global crash ready");
            child.Kill(true);Check(child.WaitForExit(15000),"global child stopped");
        }
        finally{if(!child.HasExited){child.Kill(true);child.WaitForExit();}}
    }
    Check(PatchJournal.Read(crashGlobal,7,8,9)!=null,"global journal retained");
    var cgt=new[]{new GlobalPatch.Target("a.bin",4096,Manifest([cgb])),new GlobalPatch.Target("b.bin",4096,Manifest([cga]))};
    var cgs=new[]{new CrossFileIndex.Source("a.bin",Manifest([cga])[0]),new CrossFileIndex.Source("b.bin",Manifest([cgb])[0])};
    GlobalPatch.Apply(crashGlobal,cgt,cgs,default,8192);
    int recoveredNetwork=0;
    for(int i=0;i<2;i++)
    {
        var t=cgt[i];using var f=File.Open(Path.Combine(crashGlobal,t.Name),FileMode.Open,FileAccess.ReadWrite);
        var miss=LowSpacePatch.Prepare(f,t.Length,t.Blocks,[],default);
        foreach(int j in miss){f.Position=t.Blocks[j].Offset;f.Write(i==0?cgb:cga);recoveredNetwork++;}
        f.Flush(true);
        Check(LowSpacePatch.Prepare(f,t.Length,t.Blocks,[],default).Count==0,"global recovery final");
    }
    Check(recoveredNetwork==1,"one lost volatile stash block recovered via simulated CDN");
    PatchJournal.Complete(crashGlobal,7,8,9);
    Check(PatchJournal.Read(crashGlobal,7,8,9)==null,"global recovery receipt cleared");passed++;
    Console.WriteLine("GLOBAL_PROCESS_KILL_RECOVERY_PASS");
    var huge=Enumerable.Range(0,250001).Select(i=>new LowSpacePatch.Block(i,1,new byte[20])).ToArray();
    var skipped=GlobalPatch.Apply(globalRoot,[new("a.bin",huge.Length,huge)],[],default);
    Check(skipped.Skipped&&File.ReadAllBytes(Path.Combine(globalRoot,"a.bin")).SequenceEqual(ga),"global cap pre-mutation fallback");passed++;
    Console.WriteLine("GLOBAL_GRAPH_LIMIT_PASS");
    var diskLab=Path.Combine(root,"disk-stash-crash");Directory.CreateDirectory(diskLab);
    var da=new byte[4096];var db=new byte[4096];new Random(345).NextBytes(da);new Random(346).NextBytes(db);
    File.WriteAllBytes(Path.Combine(diskLab,"a.bin"),da);File.WriteAllBytes(Path.Combine(diskLab,"b.bin"),db);
    var diskStart=new System.Diagnostics.ProcessStartInfo("dotnet"){UseShellExecute=false,RedirectStandardOutput=true};
    foreach(var arg in new[]{typeof(Program).Assembly.Location,"--global-disk-crash-worker",diskLab})diskStart.ArgumentList.Add(arg);
    using(var child=System.Diagnostics.Process.Start(diskStart))
    {
        try
        {
            var ready=child.StandardOutput.ReadLineAsync();
            Check(ready.Wait(TimeSpan.FromSeconds(15))&&ready.Result=="DISK_STASH_CRASH_READY","disk stash child ready");
            child.Kill(true);Check(child.WaitForExit(15000),"disk stash child stopped");
        }
        finally{if(!child.HasExited){child.Kill(true);child.WaitForExit();}}
    }
    var dr=new PatchReceipt(7,8,9,6);
    Check(PatchJournal.Read(diskLab,7,8,9)==dr,"disk receipt retained");
    var resumed=new DurableStash(diskLab,[dr],8192);
    Check(resumed.Bytes==4096,"one cycle block persisted");
    bool wrongBinding=false;
    try{new DurableStash(diskLab,[dr with {Target=10}],8192);}catch(InvalidDataException){wrongBinding=true;}
    Check(wrongBinding,"different target rejected");passed++;
    var dt=new[]{new GlobalPatch.Target("a.bin",4096,Manifest([db])),new GlobalPatch.Target("b.bin",4096,Manifest([da]))};
    var ds=new[]{new CrossFileIndex.Source("a.bin",Manifest([da])[0]),new CrossFileIndex.Source("b.bin",Manifest([db])[0])};
    GlobalPatch.Apply(diskLab,dt,ds,default,8192,durable:resumed);
    foreach(var t in dt)
    {
        using var f=File.Open(Path.Combine(diskLab,t.Name),FileMode.Open,FileAccess.ReadWrite);
        Check(LowSpacePatch.Prepare(f,t.Length,t.Blocks,[],default).Count==0,"durable cycle needs zero network");
    }
    Check(File.ReadAllBytes(Path.Combine(diskLab,"a.bin")).SequenceEqual(db)&&File.ReadAllBytes(Path.Combine(diskLab,"b.bin")).SequenceEqual(da),"durable cycle final bytes");
    resumed.Complete();PatchJournal.Complete(diskLab,7,8,9);
    Check(!Directory.EnumerateDirectories(diskLab,"global-stash-*").Any(),"durable stash cleaned");passed++;
    Console.WriteLine("DISK_STASH_PROCESS_KILL_ZERO_NETWORK_PASS");
    var corruptLab=Path.Combine(root,"disk-stash-corrupt");Directory.CreateDirectory(corruptLab);
    var cache=new DurableStash(corruptLab,[dr],4096);var stashBlock=Manifest([da])[0];
    Check(cache.TrySave(stashBlock,da)&&cache.Bytes==4096,"stash saved");passed++;
    Check(!cache.TrySave(Manifest([db])[0],db)&&cache.Bytes==4096,"stash capacity");passed++;
    var entry=Directory.EnumerateFiles(Directory.EnumerateDirectories(corruptLab).Single()).Single();
    File.WriteAllBytes(entry,db);
    bool corruptDenied=false;
    try{new DurableStash(corruptLab,[dr],4096);}catch(InvalidDataException){corruptDenied=true;}
    Check(corruptDenied&&File.Exists(entry),"corrupt stash preserved");passed++;
    Console.WriteLine("DISK_STASH_BUDGET_CORRUPTION_PASS");
    var singleLab=Path.Combine(root,"single-disk-crash");Directory.CreateDirectory(singleLab);
    var singlePath=Path.Combine(singleLab,"payload.bin");File.WriteAllBytes(singlePath,[..da,..db]);
    var singleStart=new System.Diagnostics.ProcessStartInfo("dotnet"){UseShellExecute=false,RedirectStandardOutput=true};
    foreach(var arg in new[]{typeof(Program).Assembly.Location,"--single-disk-crash-worker",singleLab})singleStart.ArgumentList.Add(arg);
    using(var child=System.Diagnostics.Process.Start(singleStart))
    {
        try
        {
            var ready=child.StandardOutput.ReadLineAsync();
            Check(ready.Wait(TimeSpan.FromSeconds(15))&&ready.Result=="SINGLE_DISK_CRASH_READY","single stash child ready");
            child.Kill(true);Check(child.WaitForExit(15000),"single stash child stopped");
        }
        finally{if(!child.HasExited){child.Kill(true);child.WaitForExit();}}
    }
    Check(PatchJournal.Read(singleLab,7,8,9)==dr,"single receipt retained");
    var singleCache=new DurableStash(singleLab,[dr],8192);
    Check(singleCache.Bytes==4096,"single cycle block persisted");
    using(var f=File.Open(singlePath,FileMode.Open,FileAccess.ReadWrite))
        Check(LowSpacePatch.Prepare(f,8192,Manifest([db,da]),Manifest([da,db]),default,singleCache).Count==0,"single recovery needs zero network");
    Check(File.ReadAllBytes(singlePath).SequenceEqual(db.Concat(da)),"single recovery final bytes");
    singleCache.Complete();PatchJournal.Complete(singleLab,7,8,9);passed++;
    Console.WriteLine("SINGLE_DISK_PROCESS_KILL_ZERO_NETWORK_PASS");

    // Compare hundreds of variable-length reorderings against the exact final payload.
    var durableLab=Path.Combine(root,"single-differential");Directory.CreateDirectory(durableLab);
    var durablePath=Path.Combine(durableLab,"payload.bin");
    for(int round=0;round<160;round++)
    {
        var before=Enumerable.Range(0,rng.Next(3,24)).Select(_=>Bytes(rng.Next(64,2049))).ToArray();
        var after=before.OrderBy(_=>rng.Next()).ToList();
        if(round%3==0)after.Insert(0,after[^1]);
        if(round%5==0)after.RemoveAt(after.Count-1);
        if(round%7==0)after.Insert(1,Bytes(777));
        var oldBlocks=Manifest(before);var newBlocks=Manifest(after.ToArray());
        long length=after.Sum(x=>(long)x.Length);
        File.WriteAllBytes(durablePath,before.SelectMany(x=>x).ToArray());
        int cap=round%4==0?0:8192;
        var durableCache=new DurableStash(durableLab,[dr],cap);
        using(var f=File.Open(durablePath,FileMode.Open,FileAccess.ReadWrite))
        {
            var miss=LowSpacePatch.Prepare(f,length,newBlocks,oldBlocks,default,durableCache);
            foreach(int i in miss){f.Position=newBlocks[i].Offset;f.Write(after[i]);}
            f.Flush(true);
            Check(LowSpacePatch.Prepare(f,length,newBlocks,[],default,durableCache).Count==0,"durable differential final");
        }
        Check(File.ReadAllBytes(durablePath).SequenceEqual(after.SelectMany(x=>x)),"durable differential bytes");
        Check(durableCache.PeakBytes<=cap,"single durable capacity");
        durableCache.Complete();passed++;
    }
    Console.WriteLine("SINGLE_DURABLE_DIFFERENTIAL_PASS 160 cases");
    const int mib=TransferBudget.MiB;
    Check(TransferBudget.AutoMiB(256L*mib)==64,"auto minimum");passed++;
    Check(TransferBudget.AutoMiB(1024L*mib)==128,"auto middle");passed++;
    Check(TransferBudget.AutoMiB(32768L*mib)==256,"auto maximum");passed++;
    var smallBudget=TransferBudget.Calculate(64,8,[new(mib,mib)]);
    Check(smallBudget.Workers==6&&smallBudget.EstimatedActiveBytes==64L*mib,"64 MiB budget exact");passed++;
    var largeBudget=TransferBudget.Calculate(256,8,[new(16*mib,32*mib)]);
    Check(largeBudget.Workers==2&&largeBudget.EstimatedActiveBytes==216L*mib,"large chunks reduce concurrency");passed++;
    foreach(var badChunk in new TransferBudget.ChunkSize[]{new(0,1),new(1,0),new(16*mib+1,1),new(1,32*mib+1),new(-1,1),new(1,-1)})
    {
        bool denied=false;try{TransferBudget.WorkerBytes(badChunk);}catch(InvalidDataException){denied=true;}
        Check(denied,"bad transfer chunk");passed++;
    }
    bool tooSmall=false;
    try{TransferBudget.Calculate(64,8,[new(16*mib,32*mib)]);}catch(InvalidDataException){tooSmall=true;}
    Check(tooSmall,"cannot fit even one worker");passed++;
    for(int round=0;round<200;round++)
    {
        int budget=rng.Next(64,1025), requested=rng.Next(1,65);
        var chunks=Enumerable.Range(0,rng.Next(1,12)).Select(_=>new TransferBudget.ChunkSize(rng.Next(1,16*mib+1),rng.Next(1,32*mib+1))).ToArray();
        long worker=chunks.Max(TransferBudget.WorkerBytes);
        try
        {
            var plan=TransferBudget.Calculate(budget,requested,chunks);
            Check(plan.Workers>=1&&plan.Workers<=Math.Min(8,requested)&&plan.EstimatedActiveBytes<=(long)budget*mib,"budget invariant");
            Check(plan.Workers==Math.Min(Math.Min(8,requested),((long)budget*mib-16L*mib)/worker),"optimal bounded concurrency");
        }
        catch(InvalidDataException){Check(worker>(long)(budget-16)*mib,"only impossible worker rejected");}
        passed++;
    }
    Console.WriteLine("TRANSFER_BUDGET_PASS 212 cases");
    var ioLab=Path.Combine(root,"scoped-io");Directory.CreateDirectory(ioLab);
    var ioWriter=new ScopedChunkWriter();
    const int ioFiles=40, ioChunks=12, ioSize=4096;
    var ioGates=Enumerable.Range(0,ioFiles).Select(_=>new SemaphoreSlim(1)).ToArray();
    var ioPayload=Enumerable.Range(0,ioFiles).Select(_=>Enumerable.Range(0,ioChunks).Select(_=>Bytes(ioSize)).ToArray()).ToArray();
    try
    {
        for(int i=0;i<ioFiles;i++)File.WriteAllBytes(Path.Combine(ioLab,$"f{i}.bin"),new byte[ioChunks*ioSize]);
        var jobs=Enumerable.Range(0,ioFiles).SelectMany(i=>Enumerable.Range(0,ioChunks).Select(j=>(i,j))).OrderBy(_=>rng.Next()).ToArray();
        await Parallel.ForEachAsync(jobs,new ParallelOptions{MaxDegreeOfParallelism=6},async (job,ct)=>{
            await ioWriter.WriteAsync(ioLab,$"f{job.i}.bin",ioChunks*ioSize,job.j*ioSize,ioPayload[job.i][job.j],ioGates[job.i],ct);
        });
        Check(ioWriter.Active==0&&ioWriter.Peak>=1&&ioWriter.Peak<=6,"bounded scoped handles");passed++;
        for(int i=0;i<ioFiles;i++)
        {
            Check(File.ReadAllBytes(Path.Combine(ioLab,$"f{i}.bin")).SequenceEqual(ioPayload[i].SelectMany(x=>x)),"concurrent exact bytes");
            using var probe=File.Open(Path.Combine(ioLab,$"f{i}.bin"),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            Check(probe.Length==ioChunks*ioSize,"exclusive reopen after scoped writes");passed++;
        }
        var snapshot=File.ReadAllBytes(Path.Combine(ioLab,"f0.bin"));
        foreach(long offset in new long[]{-1,ioChunks*ioSize-1,long.MaxValue})
        {
            bool denied=false;
            try{await ioWriter.WriteAsync(ioLab,"f0.bin",ioChunks*ioSize,offset,new byte[4],ioGates[0],default);}
            catch(InvalidDataException){denied=true;}
            Check(denied,"bounds rejection");passed++;
        }
        bool sizeDenied=false;
        try{await ioWriter.WriteAsync(ioLab,"f0.bin",ioChunks*ioSize+1,0,new byte[4],ioGates[0],default);}
        catch(InvalidDataException){sizeDenied=true;}
        Check(sizeDenied&&ioWriter.Active==0&&ioGates[0].CurrentCount==1,"size failure releases handle and gate");passed++;
        using(var cancelIo=new CancellationTokenSource())
        {
            await ioGates[0].WaitAsync();
            try
            {
                var pendingIo=ioWriter.WriteAsync(ioLab,"f0.bin",ioChunks*ioSize,0,new byte[4],ioGates[0],cancelIo.Token);
                cancelIo.Cancel();bool cancelled=false;
                try{await pendingIo;}catch(OperationCanceledException){cancelled=true;}
                Check(cancelled&&ioGates[0].CurrentCount==0,"cancel while waiting does not release foreign gate");passed++;
            }
            finally{ioGates[0].Release();}
        }
        Check(File.ReadAllBytes(Path.Combine(ioLab,"f0.bin")).SequenceEqual(snapshot),"rejected writes preserve bytes");passed++;
        Console.WriteLine($"SCOPED_IO_PASS files={ioFiles} writes={jobs.Length} peakHandles={ioWriter.Peak} activeHandles={ioWriter.Active}");
    }
    finally{foreach(var gate in ioGates)gate.Dispose();}
    var originalBinding=new PublicBuildBinding(1007,123,new Dictionary<uint,ulong>{{1004,ulong.MaxValue-1},{1005,12345678901234567890UL}});
    originalBinding.RequireSame(new PublicBuildBinding(1007,123,new Dictionary<uint,ulong>{{1005,12345678901234567890UL},{1004,ulong.MaxValue-1}}));
    passed++;
    foreach(var changedBinding in new PublicBuildBinding[]{
        new(1008,123,new Dictionary<uint,ulong>{{1004,ulong.MaxValue-1},{1005,12345678901234567890UL}}),
        new(1007,124,new Dictionary<uint,ulong>{{1004,ulong.MaxValue-1},{1005,12345678901234567890UL}}),
        new(1007,123,new Dictionary<uint,ulong>{{1004,ulong.MaxValue-2},{1005,12345678901234567890UL}}),
        new(1007,123,new Dictionary<uint,ulong>{{1004,ulong.MaxValue-1}}),
        new(1007,123,new Dictionary<uint,ulong>{{1004,ulong.MaxValue-1},{1005,12345678901234567890UL},{1006,9}}),
        null})
    {
        bool denied=false;try{originalBinding.RequireSame(changedBinding);}catch(InvalidDataException){denied=true;}
        Check(denied,"changed public binding rejected");passed++;
    }
    foreach(var invalid in new (uint App,uint Build,KeyValuePair<uint,ulong>[] Depots)[]{
        (0,123,[new(1004,9)]),(1007,0,[new(1004,9)]),(1007,123,[]),
        (1007,123,[new(0,9)]),(1007,123,[new(1004,0)]),(1007,123,[new(1004,ulong.MaxValue)]),
        (1007,123,[new(1004,9),new(1004,10)])})
    {
        bool denied=false;try{new PublicBuildBinding(invalid.App,invalid.Build,invalid.Depots);}catch(InvalidDataException){denied=true;}
        Check(denied,"invalid public binding rejected");passed++;
    }
    var mutable=new Dictionary<uint,ulong>{{1004,9}};
    var immutable=new PublicBuildBinding(1007,123,mutable);mutable[1004]=10;
    immutable.RequireManifests(new Dictionary<uint,ulong>{{1004,9}});passed++;
    var compared=ManifestComparison.Describe(ulong.MaxValue-1,ulong.MaxValue-1,"public",123,false);
    Check(compared.Status=="same"&&compared.ManifestId=="18446744073709551614"&&compared.InstalledManifestId==compared.ManifestId&&compared.BranchBuild=="123","lossless manifest equality");passed++;
    Check(ManifestComparison.Describe(10,9,"public",123,true).Status=="different","historical manifest mismatch");passed++;
    var unknown=ManifestComparison.Describe(10,null,"public",0,false);
    Check(unknown.Status=="unknown"&&unknown.InstalledManifestId==null&&unknown.BranchBuild==null,"unknown metadata not guessed");passed++;
    Console.WriteLine("PUBLIC_BUILD_BINDING_PASS 18 cases");
    var boundaryLab=Path.Combine(root,"handoff-boundary");Directory.CreateDirectory(boundaryLab);
    foreach(var mode in new[]{"build","manifest","acf","temp","pending","stash","backup","success"})
    {
        var dir=Path.Combine(boundaryLab,mode);Directory.CreateDirectory(dir);
        var acf=Path.Combine(dir,"appmanifest_1007.acf");
        var temp=acf+".tmp";var backup=acf+".bak";
        var before=Bytes(256);var next=Bytes(257);var external=Bytes(258);
        File.WriteAllBytes(acf,before);File.WriteAllBytes(temp,next);
        bool denied=false;
        try
        {
            await HandoffCommit.ReplaceAsync(acf,temp,backup,before,()=>{
                if(mode=="build")originalBinding.RequireSame(new PublicBuildBinding(1007,124,new Dictionary<uint,ulong>{{1004,ulong.MaxValue-1},{1005,12345678901234567890UL}}));
                if(mode=="manifest")originalBinding.RequireSame(new PublicBuildBinding(1007,123,new Dictionary<uint,ulong>{{1004,ulong.MaxValue-2},{1005,12345678901234567890UL}}));
                if(mode=="acf")File.WriteAllBytes(acf,external);
                if(mode=="temp")File.WriteAllBytes(temp,external);
                if(mode=="pending")File.WriteAllText(Path.Combine(dir,"pending-1004.json"),"{}");
                if(mode=="stash")Directory.CreateDirectory(Path.Combine(dir,"global-stash-fixture"));
                if(mode=="backup")File.WriteAllBytes(backup,external);
                return Task.CompletedTask;
            });
        }
        catch(Exception e) when(e is InvalidDataException || e is IOException){denied=true;}
        Check(denied==(mode!="success"),"handoff boundary outcome "+mode);
        Check(File.ReadAllBytes(acf).SequenceEqual(mode=="success"?next:mode=="acf"?external:before),"handoff boundary original "+mode);
        if(mode=="success")Check(File.ReadAllBytes(backup).SequenceEqual(before)&&!File.Exists(temp),"successful original backup");
        else if(mode=="backup")Check(File.ReadAllBytes(backup).SequenceEqual(external),"existing backup not overwritten");
        else Check(!File.Exists(backup),"denied handoff creates no backup");
        passed++;
    }
    Console.WriteLine("HANDOFF_COMMIT_BOUNDARY_PASS 8 cases");
    const long allocationUnit=4096;
    Check(DiskBudget.Round(0,allocationUnit)==0&&DiskBudget.Round(1,allocationUnit)==4096&&DiskBudget.Round(4097,allocationUnit)==8192,"cluster rounding");passed++;
    Check(DiskBudget.Growth(0,1,0,false,allocationUnit)==4096,"one byte new file allocates cluster");passed++;
    Check(DiskBudget.Growth(1,4096,4096,false,allocationUnit)==0,"dense allocated cluster reused");passed++;
    Check(DiskBudget.Growth(1,4096,0,false,allocationUnit)==4096,"resident data no unallocated credit");passed++;
    Check(DiskBudget.Growth(4096,4097,4096,false,allocationUnit)==4096,"cluster boundary growth");passed++;
    Check(DiskBudget.Growth(8192,4096,8192,false,allocationUnit)==0,"shrink no negative credit");passed++;
    Check(DiskBudget.Growth(8192,8192,4096,false,allocationUnit)==8192,"sparse allocation conservative");passed++;
    Check(DiskBudget.Growth(8192,8192,8192,true,allocationUnit)==8192,"special allocation conservative");passed++;
    Check(DiskBudget.Growth(8192,8192,null,false,allocationUnit)==8192,"unknown allocation conservative");passed++;
    Check(DiskBudget.EffectiveFree(500,100)==100&&DiskBudget.EffectiveFree(100,500)==100&&DiskBudget.EffectiveFree(100,null)==100,"cap only lowers free space");passed++;
    Check(!DiskBudget.Fits(DiskBudget.Reserve-1,0)&&DiskBudget.Fits(DiskBudget.Reserve,0)&&!DiskBudget.Fits(DiskBudget.Reserve,1)&&DiskBudget.Fits(DiskBudget.Reserve+1,1),"exact admission boundary");passed++;
    bool allocationOverflow=false;
    try{DiskBudget.Round(long.MaxValue,allocationUnit);}catch(OverflowException){allocationOverflow=true;}
    Check(allocationOverflow,"allocation overflow denied");passed++;
    var diskVolume=DiskBudget.Query(root);
    Check(diskVolume.FreeBytes>=0&&diskVolume.AllocationUnit>0,"native volume query");passed++;
    var diskProbe=Path.Combine(root,"allocation-probe.bin");
    File.WriteAllBytes(diskProbe,Bytes(1024*1024));
    using(var probe=File.Open(diskProbe,FileMode.Open,FileAccess.Read,FileShare.Read))
    {
        var allocated=DiskBudget.Allocated(probe);
        Check(allocated.HasValue&&allocated.Value>=1024*1024,"native allocation query");
        Check(DiskBudget.Growth(probe.Length,probe.Length,allocated,false,diskVolume.AllocationUnit)==0,"dense actual allocation reuse");
        passed++;
    }
    for(int round=0;round<200;round++)
    {
        long oldSize=rng.NextInt64(0,1L<<40),newSize=rng.NextInt64(0,1L<<40);
        long unit=1L<<rng.Next(9,17);
        long oldAllocated=DiskBudget.Round(oldSize,unit);
        long growth=DiskBudget.Growth(oldSize,newSize,oldAllocated,false,unit);
        Check(growth==Math.Max(0,DiskBudget.Round(newSize,unit)-oldAllocated)&&growth%unit==0,"64-bit allocation invariant");
        Check(DiskBudget.Growth(oldSize,newSize,oldAllocated,true,unit)==DiskBudget.Round(newSize,unit),"special growth invariant");
        passed++;
    }
    Console.WriteLine($"DISK_BUDGET_PASS 214 cases unit={diskVolume.AllocationUnit} free={diskVolume.FreeBytes}");
    var mixedLab=Path.Combine(root,"mixed-cache-cycle");Directory.CreateDirectory(mixedLab);
    var qa=Bytes(1024);var qb=Bytes(1024);var qc=Bytes(1024);var qd=Bytes(1024);
    // The cache sink has an incoming dependency from a real cyclic reader.
    var cachedX=Bytes(1024);
    var mixedOriginal=new[]{qa,qb,qc,qd}.SelectMany(v=>v).ToArray();
    var mixedExpected=new[]{cachedX,qc.Concat(qd).ToArray(),qa.Concat(qb).ToArray()};
    var mixedBlocks=Manifest(mixedExpected);
    var mixedDonors=Manifest([qa.Concat(qb).ToArray(),qc.Concat(qd).ToArray()]);
    foreach(bool globalMode in new[]{false,true})
    {
        var lab=Path.Combine(mixedLab,globalMode?"global":"single");Directory.CreateDirectory(lab);
        var path=Path.Combine(lab,"payload.bin");File.WriteAllBytes(path,mixedOriginal);
        var mixedCache=new DurableStash(lab,[dr],8192);
        Check(mixedCache.TrySave(mixedBlocks[0],cachedX),"seed recovered sink");
        mixedCache=new DurableStash(lab,[dr],8192);
        if(globalMode)
        {
            var result=GlobalPatch.Apply(lab,[new("payload.bin",5120,mixedBlocks)],
                mixedDonors.Select(b=>new CrossFileIndex.Source("payload.bin",b)),default,durable:mixedCache);
            Check(result.Deferred==0,"mixed global zero deferred");
        }
        using(var f=File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            Check(LowSpacePatch.Prepare(f,5120,mixedBlocks,mixedDonors,default,mixedCache).Count==0,"mixed cached cycle zero CDN");
        Check(File.ReadAllBytes(path).SequenceEqual(mixedExpected.SelectMany(v=>v)),"mixed cached cycle bytes");
        mixedCache.Complete();passed++;
    }
    Console.WriteLine("RECOVERED_CACHE_CYCLE_PASS 2 cases");
    // Abort after a flushed destination write, before cache release.
    foreach(bool globalMode in new[]{false,true})
    {
        var faultLab=Path.Combine(root,globalMode?"global-io-fault":"single-io-fault");Directory.CreateDirectory(faultLab);
        var path=Path.Combine(faultLab,"payload.bin");
        var originalBlocks=Manifest([da,db]);var finalBlocks=Manifest([db,da]);
        var gaBlock=Manifest([da]);var gbBlock=Manifest([db]);
        var faultTargets=new GlobalPatch.Target[]{new("a.bin",4096,gbBlock),new("b.bin",4096,gaBlock)};
        var faultSources=new CrossFileIndex.Source[]{new("a.bin",gaBlock[0]),new("b.bin",gbBlock[0])};
        if(globalMode){File.WriteAllBytes(Path.Combine(faultLab,"a.bin"),da);File.WriteAllBytes(Path.Combine(faultLab,"b.bin"),db);}
        else File.WriteAllBytes(path,[..da,..db]);
        PatchJournal.Begin(faultLab,dr);
        var faultCache=new DurableStash(faultLab,[dr],8192);
        bool aborted=false;
        try
        {
            Action<int> inject=count=>{if(count==1)throw new IOException("Injected post-flush failure");};
            if(globalMode)GlobalPatch.Apply(faultLab,faultTargets,faultSources,default,durableWriteProgress:inject,durable:faultCache);
            else
            {
                using var f=File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                LowSpacePatch.Prepare(f,8192,finalBlocks,originalBlocks,default,faultCache,inject);
            }
        }
        catch(IOException e) when(e.Message=="Injected post-flush failure"){aborted=true;}
        Check(aborted&&PatchJournal.Read(faultLab,7,8,9)==dr,"fault preserves pending receipt");
        faultCache=new DurableStash(faultLab,[dr],8192);
        Check(faultCache.Bytes==4096,"fault preserves cycle data");
        if(globalMode)
        {
            GlobalPatch.Apply(faultLab,faultTargets,faultSources,default,durable:faultCache);
            foreach(var target in faultTargets)
            {
                using var f=File.Open(Path.Combine(faultLab,target.Name),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
                Check(LowSpacePatch.Prepare(f,target.Length,target.Blocks,[],default,faultCache).Count==0,"global fault recovery zero CDN");
            }
            Check(File.ReadAllBytes(Path.Combine(faultLab,"a.bin")).SequenceEqual(db)&&File.ReadAllBytes(Path.Combine(faultLab,"b.bin")).SequenceEqual(da),"global fault recovery exact bytes");
        }
        else
        {
            using(var f=File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
                Check(LowSpacePatch.Prepare(f,8192,finalBlocks,originalBlocks,default,faultCache).Count==0,"fault recovery zero CDN");
            Check(File.ReadAllBytes(path).SequenceEqual(db.Concat(da)),"fault recovery exact bytes");
        }
        faultCache.Complete();PatchJournal.Complete(faultLab,7,8,9);passed++;
    }
    Console.WriteLine("POST_FLUSH_IO_RECOVERY_PASS 2 cases");
    var badDonorPath=Path.Combine(root,"malformed-donor.bin");File.WriteAllBytes(badDonorPath,da);
    using(var f=File.Open(badDonorPath,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
    {
        var malformedDonors=new LowSpacePatch.Block[]{null,new(-1,4096,SHA1.HashData(db)),new(long.MaxValue,4096,SHA1.HashData(db)),new(0,4096,null),new(0,0,SHA1.HashData(db))};
        Check(LowSpacePatch.Prepare(f,4096,Manifest([db]),malformedDonors,default).SequenceEqual(new[]{0}),"malformed donor safe fallback");
        Check(!LowSpacePatch.Matches(f,new(0,-1,SHA1.HashData(da)),0),"invalid match denied");passed++;
    }
    Console.WriteLine("MALFORMED_SINGLE_DONOR_PASS");
    var currentLab=Path.Combine(root,"current-receipt");Directory.CreateDirectory(currentLab);
    var digest=new string('a',64);
    var pinned=new PublicBuildBinding(7,123,new Dictionary<uint,ulong>{{8,9},{10,11}});
    CurrentUpdateReceipt.RequireAbsent(currentLab);CurrentUpdateReceipt.RequireCompatible(currentLab,pinned,digest);passed++;
    CurrentUpdateReceipt.Begin(currentLab,pinned,digest);
    string receiptPath=Path.Combine(currentLab,"current-update.json");
    byte[] originalReceipt=File.ReadAllBytes(receiptPath);
    CurrentUpdateReceipt.Begin(currentLab,new PublicBuildBinding(7,123,new Dictionary<uint,ulong>{{10,11},{8,9}}),digest.ToUpperInvariant());
    Check(File.ReadAllBytes(receiptPath).SequenceEqual(originalReceipt),"idempotent canonical current receipt");passed++;
    foreach(var variant in new[]{
        new PublicBuildBinding(7,124,new Dictionary<uint,ulong>{{8,9},{10,11}}),
        new PublicBuildBinding(8,123,new Dictionary<uint,ulong>{{8,9},{10,11}}),
        new PublicBuildBinding(7,123,new Dictionary<uint,ulong>{{8,99},{10,11}}),
        new PublicBuildBinding(7,123,new Dictionary<uint,ulong>{{8,9}})})
    {
        bool rejected=false;try{CurrentUpdateReceipt.Begin(currentLab,variant,digest);}catch(InvalidDataException){rejected=true;}
        Check(rejected&&File.ReadAllBytes(receiptPath).SequenceEqual(originalReceipt),"different transaction preserves original");passed++;
    }
    bool wrongDigest=false;try{CurrentUpdateReceipt.RequirePresent(currentLab,pinned,new string('b',64));}catch(InvalidDataException){wrongDigest=true;}
    Check(wrongDigest,"wrong original ACF binding rejected");passed++;
    bool alternateMode=false;try{CurrentUpdateReceipt.RequireAbsent(currentLab);}catch(InvalidDataException){alternateMode=true;}
    Check(alternateMode,"alternate operation denied while receipt present");passed++;
    File.WriteAllText(receiptPath,"{}");
    bool corruptReceipt=false;try{CurrentUpdateReceipt.Complete(currentLab,pinned,digest);}catch(InvalidDataException){corruptReceipt=true;}
    Check(corruptReceipt&&File.ReadAllText(receiptPath)=="{}","corrupt receipt preserved");passed++;
    File.WriteAllBytes(receiptPath,originalReceipt);
    CurrentUpdateReceipt.Complete(currentLab,pinned,digest);CurrentUpdateReceipt.RequireAbsent(currentLab);
    Check(!File.Exists(receiptPath),"matching completion removes receipt");passed++;
    Directory.CreateDirectory(receiptPath);
    bool directoryReceipt=false;try{CurrentUpdateReceipt.RequireAbsent(currentLab);}catch(InvalidDataException){directoryReceipt=true;}
    Check(directoryReceipt,"directory receipt denied");passed++;
    Directory.Delete(receiptPath);
    bool missingReceipt=false;try{CurrentUpdateReceipt.Complete(currentLab,pinned,digest);}catch(InvalidDataException){missingReceipt=true;}
    Check(missingReceipt,"missing completion denied");passed++;
    Console.WriteLine("CURRENT_UPDATE_RECEIPT_PASS 12 cases");

    var witnessRoot=Path.Combine(root,"handoff-witness-tests");Directory.CreateDirectory(witnessRoot);
    foreach(var mode in new[]{"before-replace","normal","intent-removed","wrong-app","wrong-digest","changed-acf","changed-backup","changed-intent","pending","same-bytes"})
    {
        var wmeta=Path.Combine(witnessRoot,mode);Directory.CreateDirectory(wmeta);
        var wacf=Path.Combine(wmeta,"appmanifest_7.acf");
        var wtemp=wacf+".tmp";var wint=Path.Combine(wmeta,"current-update.json");var wpath=Path.Combine(wmeta,"handoff-witness.json");
        byte[] wold=Bytes(256),wnew=mode=="same-bytes"?wold:Bytes(257);
        string whash=Convert.ToHexString(SHA256.HashData(wold));
        var wbackup=wacf+"."+whash+".bak";
        File.WriteAllBytes(wacf,wold);File.WriteAllBytes(wtemp,wnew);
        CurrentUpdateReceipt.Begin(wmeta,pinned,whash);
        if(mode=="before-replace")HandoffWitness.Prepare(wmeta,7,wacf,wtemp);
        else await HandoffCommit.ReplaceAsync(wacf,wtemp,wbackup,wold,null,()=>HandoffWitness.Prepare(wmeta,7,wacf,wtemp));
        if(mode=="intent-removed")File.Delete(wint);
        if(mode=="changed-acf")File.WriteAllBytes(wacf,Bytes(258));
        if(mode=="changed-backup")File.WriteAllBytes(wbackup,Bytes(258));
        if(mode=="changed-intent")File.WriteAllText(wint,"{}");
        if(mode=="pending")File.WriteAllText(Path.Combine(wmeta,"pending-8.json"),"{}");
        var acfBefore=File.ReadAllBytes(wacf);var witnessBefore=File.ReadAllBytes(wpath);
        var intentBefore=File.Exists(wint)?File.ReadAllBytes(wint):null;
        bool shouldPass=mode=="normal"||mode=="intent-removed"||mode=="same-bytes";
        bool rejected=false;
        try{HandoffWitness.RecoverCommitted(wmeta,mode=="wrong-app"?8u:7u,mode=="wrong-digest"?new string('0',64):whash);}
        catch(Exception e) when(e is IOException||e is InvalidDataException){rejected=true;}
        Check(rejected!=shouldPass,"witness outcome "+mode);
        Check(File.ReadAllBytes(wacf).SequenceEqual(acfBefore),"cleanup never rewrites ACF "+mode);
        if(shouldPass)Check(!File.Exists(wpath)&&!File.Exists(wint)&&File.ReadAllBytes(wbackup).SequenceEqual(wold),"witness cleanup "+mode);
        else Check(File.ReadAllBytes(wpath).SequenceEqual(witnessBefore)&&((intentBefore==null&&!File.Exists(wint))||(intentBefore!=null&&File.ReadAllBytes(wint).SequenceEqual(intentBefore))),"failed recovery preserves records "+mode);
        passed++;
    }
    Console.WriteLine("HANDOFF_WITNESS_RECOVERY_PASS 10 cases");

    Check(Enumerable.Range(1,8).Select(TransferRetryBudget.DelayMilliseconds).SequenceEqual(new[]{0,250,500,1000,2000,4000,4000,4000}),"retry delay schedule");passed++;
    var retryCancel=new TransferRetryBudget();
    Check(await retryCancel.NextAsync(default),"initial attempt");
    using(var cancelDelay=new CancellationTokenSource())
    {
        cancelDelay.CancelAfter(30);
        bool canceled=false;try{await retryCancel.NextAsync(cancelDelay.Token);}catch(OperationCanceledException){canceled=true;}
        Check(canceled&&retryCancel.Attempts==1,"retry delay cancellation");
    }
    passed++;
    await LoopbackRecovery.Run(root,false);passed++;
    await LoopbackRecovery.Run(root,true);passed++;
    Console.WriteLine("TRANSFER_RETRY_NETWORK_PASS 4 cases");

    if(OperatingSystem.IsWindows())
    {
        string useRoot=Path.Combine(root,"live-use-probe");Directory.CreateDirectory(useRoot);
        string sub=Path.Combine(useRoot,"sub");Directory.CreateDirectory(sub);
        string first=Path.Combine(useRoot,"a.bin"),second=Path.Combine(sub,"b.bin");
        byte[] firstBytes=Bytes(4096),secondBytes=Bytes(8192);
        File.WriteAllBytes(first,firstBytes);File.WriteAllBytes(second,secondBytes);
        int checkpoints=0;
        var observed=LiveUseProbe.Inspect(useRoot,()=>checkpoints++);
        Check(observed.Files==2&&observed.Directories==2&&observed.Bytes==12288&&checkpoints==2,"read-only use probe inventory");passed++;
        using(var busy=File.Open(second,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            bool denied=false;try{LiveUseProbe.Inspect(useRoot,()=>{});}catch(IOException){denied=true;}
            Check(denied,"existing reader excludes exclusive file probe");passed++;
        }
        bool capDenied=false;try{LiveUseProbe.Inspect(useRoot,()=>{},1);}catch(InvalidDataException){capDenied=true;}
        Check(capDenied,"bounded file-use inventory");passed++;
        int lifecycleChecks=0;
        bool interrupted=false;
        try{LiveUseProbe.Inspect(useRoot,()=>{if(++lifecycleChecks==2)throw new InvalidDataException("Simulated client restart");});}
        catch(InvalidDataException){interrupted=true;}
        Check(interrupted&&lifecycleChecks==2,"client lifecycle checkpoint denial");passed++;
        using(var exclusive=File.Open(second,FileMode.Open,FileAccess.Read,FileShare.None))
            Check(exclusive.Length==8192,"no leaked probe handles");
        Check(File.ReadAllBytes(first).SequenceEqual(firstBytes)&&File.ReadAllBytes(second).SequenceEqual(secondBytes),"probe preserved bytes");passed++;
        Console.WriteLine("LIVE_USE_PROBE_PASS 5 cases");
    }
    else
    {
        bool denied=false;try{LiveUseProbe.Inspect(root,()=>{});}catch(PlatformNotSupportedException){denied=true;}
        Check(denied,"unsupported live file-use probe platform denied");passed++;
        Console.WriteLine("LIVE_USE_PROBE_PLATFORM_DENIAL_PASS");
    }

    var scanBinding = new PublicBuildBinding(1007, 42, new Dictionary<uint,ulong>{{1004,123}});
    Check(DesktopUpdateStatus.Classify(42,new Dictionary<uint,ulong>{{1004,123}},scanBinding,false)=="current","scan current exact binding");passed++;
    Check(DesktopUpdateStatus.Classify(41,new Dictionary<uint,ulong>{{1004,123}},scanBinding,false)=="available","scan build changed");passed++;
    Check(DesktopUpdateStatus.Classify(42,new Dictionary<uint,ulong>{{1004,122}},scanBinding,false)=="available","scan manifest changed");passed++;
    Check(DesktopUpdateStatus.Classify(42,new Dictionary<uint,ulong>{{1004,123}},scanBinding,true)=="local-pending","scan pending Steam state");passed++;
    Check(DesktopUpdateStatus.Classify(42,new Dictionary<uint,ulong>{{1005,123}},scanBinding,false)=="unknown","scan depot identity differs");passed++;
    Check(DesktopUpdateStatus.Classify(0,new Dictionary<uint,ulong>{{1004,123}},scanBinding,false)=="unknown","scan unknown build");passed++;
    Console.WriteLine("DESKTOP_UPDATE_CLASSIFICATION_PASS 6 cases");
    var batchJobs = Enumerable.Range(1,3).Select(i => new UpdateBatch.Job((uint)i,new PublicBuildBinding((uint)i,42,new Dictionary<uint,ulong>{{1004,123}}))).ToArray();
    var order=new List<uint>();
    var batch=await UpdateBatch.RunAsync(batchJobs,(job,ct)=>{order.Add(job.AppId);return Task.FromResult(job.AppId==2?UpdateBatch.Outcome.Skipped:UpdateBatch.Outcome.Verified);},CancellationToken.None);
    Check(order.SequenceEqual(new uint[]{1,2,3})&&batch.Length==3&&batch[1].Status==UpdateBatch.Outcome.Skipped,"batch sequential verified and safe skip");passed++;
    order.Clear();
    batch=await UpdateBatch.RunAsync(batchJobs,(job,ct)=>{order.Add(job.AppId);return Task.FromResult(job.AppId==2?UpdateBatch.Outcome.RecoveryRequired:UpdateBatch.Outcome.Verified);},CancellationToken.None);
    Check(order.SequenceEqual(new uint[]{1,2})&&batch.Length==2&&batch[^1].Status==UpdateBatch.Outcome.RecoveryRequired,"batch recovery stops next app");passed++;
    order.Clear();
    batch=await UpdateBatch.RunAsync(batchJobs,(job,ct)=>{order.Add(job.AppId);throw new IOException("fixture failure");},CancellationToken.None);
    Check(order.SequenceEqual(new uint[]{1})&&batch.Single().Status==UpdateBatch.Outcome.RecoveryRequired,"batch uncertain exception stops");passed++;
    using(var stopBatch=new CancellationTokenSource()){
        stopBatch.Cancel();
        batch=await UpdateBatch.RunAsync(batchJobs,(job,ct)=>throw new InvalidOperationException("must not execute"),stopBatch.Token);
        Check(batch.Single().Status==UpdateBatch.Outcome.Cancelled,"batch cancellation before execution");passed++;
    }
    bool batchDenied=false;
    try{await UpdateBatch.RunAsync(new[]{batchJobs[0],batchJobs[0]},(job,ct)=>throw new InvalidOperationException("must not execute"),CancellationToken.None);}
    catch(InvalidDataException){batchDenied=true;}
    Check(batchDenied,"batch duplicate app rejected before execution");passed++;
    batchDenied=false;
    try{await UpdateBatch.RunAsync(new[]{batchJobs[0] with{AppId=99}},(job,ct)=>throw new InvalidOperationException("must not execute"),CancellationToken.None);}
    catch(InvalidDataException){batchDenied=true;}
    Check(batchDenied,"batch wrong target rejected before execution");passed++;
    Console.WriteLine("UPDATE_BATCH_SCHEDULER_PASS 6 cases");
    var clientTarget=new PublicBuildBinding(1007,42,new Dictionary<uint,ulong>{{1004,123},{1005,456}});
    string logLine(string e,uint app=1007)=>"[2026-12-14 20:00:00] AppID "+app+" "+e+"\n";
    string finish=logLine("finished update, 2 mounted depots (BuildID 42) : 1004 (123),1005 (456),");
    string installed=logLine("state changed : Fully Installed,");
    string success=logLine("scheduler finished : removed from schedule (result No Error, state 0xc)");
    string evidence=finish+installed+success;
    var completed=SteamClientEvidence.Observation.Completed;
    var pending=SteamClientEvidence.Observation.Pending;
    var clientUnknown=SteamClientEvidence.Observation.Unknown;
    SteamClientEvidence.Observation ParseEvidence(string text)=>SteamClientEvidence.Parse(text.Split('\n'),clientTarget);
    Check(ParseEvidence(evidence)==completed,"client exact target completion");passed++;
    Check(ParseEvidence(installed+success)==pending,"client state alone insufficient");passed++;
    Check(ParseEvidence(finish+success)==pending,"client no installed event insufficient");passed++;
    Check(ParseEvidence(evidence.Replace("BuildID 42","BuildID 41"))==clientUnknown,"client wrong build");passed++;
    Check(ParseEvidence(evidence.Replace("1005 (456)","1005 (457)"))==clientUnknown,"client wrong manifest");passed++;
    Check(ParseEvidence(evidence.Replace("1005 (456)","1004 (123)"))==clientUnknown,"client duplicate depot");passed++;
    Check(ParseEvidence(evidence.Replace("AppID 1007","AppID 1008"))==pending,"client unrelated app");passed++;
    Check(ParseEvidence(evidence+logLine("update canceled : Disabled (Suspended)"))==SteamClientEvidence.Observation.Failed,"client cancellation invalidates");passed++;
    Check(ParseEvidence(evidence+logLine("update started : download 0/1"))==pending,"client new transaction invalidates");passed++;
    Check(ParseEvidence(evidence.Replace("result No Error","result Disk Write Failure"))==SteamClientEvidence.Observation.Failed,"client error denial");passed++;
    string logPath=Path.Combine(root,"client-evidence.log");
    File.WriteAllText(logPath,evidence);
    var cursor=SteamClientEvidence.Capture(logPath);
    Check(SteamClientEvidence.Observe(logPath,cursor,clientTarget)==pending,"client historical event excluded");passed++;
    File.AppendAllText(logPath,finish+installed+success.TrimEnd('\n'));
    Check(SteamClientEvidence.Observe(logPath,cursor,clientTarget)==pending,"client partial final record excluded");passed++;
    File.AppendAllText(logPath,"\n");
    Check(SteamClientEvidence.Observe(logPath,cursor,clientTarget)==completed,"client fresh append accepted");passed++;
    File.WriteAllText(logPath,new string('x',(int)cursor.Offset)+"\n"+evidence);
    Check(SteamClientEvidence.Observe(logPath,cursor,clientTarget)==clientUnknown,"client overwritten log rejected");passed++;
    File.WriteAllText(logPath,"");
    Check(SteamClientEvidence.Observe(logPath,cursor,clientTarget)==clientUnknown,"client truncated log rejected");passed++;
    File.WriteAllText(logPath,evidence);
    var rotationCursor=SteamClientEvidence.Capture(logPath);
    var rotated=logPath+".rotated";
    File.Move(logPath,rotated);
    File.WriteAllText(logPath,evidence+evidence);
    Check(SteamClientEvidence.Observe(logPath,rotationCursor,clientTarget)==clientUnknown,"client rotated identical prefix rejected");passed++;
    Console.WriteLine("STEAM_CLIENT_EVIDENCE_PASS 16 cases");
    string donorRoot=Path.Combine(root,"bounded-donors");
    Directory.CreateDirectory(donorRoot);
    byte[] donorData=Enumerable.Range(0,4096).Select(i=>(byte)(i%251)).ToArray();
    File.WriteAllBytes(Path.Combine(donorRoot,"old.bin"),donorData);
    var donorBlock=new LowSpacePatch.Block(0,donorData.Length,SHA1.HashData(donorData));
    var donor=new CrossFileIndex.Source("old.bin",donorBlock);
    var donorIndex=new CrossFileIndex(donorRoot,new[]{donor},1);
    Check(donorIndex.SourceCount==1&&!donorIndex.Truncated&&donorIndex.TryRead(donorBlock).AsSpan().SequenceEqual(donorData),"bounded donor exact match");passed++;
    var capped=new CrossFileIndex(donorRoot,Enumerable.Repeat(donor,10000),8);
    Check(capped.Truncated&&capped.SourceCount==8&&capped.TryRead(donorBlock).AsSpan().SequenceEqual(donorData),"bounded donor index cap preserves accepted candidates");passed++;
    var malformedDonor=new CrossFileIndex(donorRoot,new[]{donor with{Block=donorBlock with{Length=2048}},donor},2);
    Check(malformedDonor.TryRead(donorBlock).AsSpan().SequenceEqual(donorData),"bounded donor identity includes length");passed++;
    var digestBefore=SHA256.HashData(File.ReadAllBytes(Path.Combine(donorRoot,"old.bin")));
    Check(donorIndex.TryRead(donorBlock with{Hash=new byte[20]})==null&&digestBefore.AsSpan().SequenceEqual(SHA256.HashData(File.ReadAllBytes(Path.Combine(donorRoot,"old.bin")))),"bounded donor invalid hash read-only denial");passed++;
    File.WriteAllBytes(Path.Combine(donorRoot,"old.bin"),new byte[donorData.Length]);
    Check(donorIndex.TryRead(donorBlock)==null,"bounded donor rehash rejects changed bytes");passed++;
    var absent=new CrossFileIndex(donorRoot,new[]{donor with{Name="missing.bin"}},1);
    Check(absent.SourceCount==0&&absent.TryRead(donorBlock)==null,"missing donor fallback");passed++;
    Check(!donorIndex.HasMatching(donorBlock),"planner rejects changed donor");passed++;
    File.WriteAllBytes(Path.Combine(donorRoot,"old.bin"),donorData);
    Check(donorIndex.HasMatching(donorBlock)&&!donorIndex.HasMatching(donorBlock with{Hash=new byte[20]}),"planner verifies donor without returned payload");passed++;
    var keyCap=new CrossFileIndex(donorRoot,Enumerable.Repeat(donor,33),33);
    Check(keyCap.SourceCount==32&&keyCap.Truncated&&keyCap.HasMatching(donorBlock),"per-key truncation is reported");passed++;
    using(var stop=new CancellationTokenSource())
    {
        stop.Cancel();
        bool cancelled=false;
        try{_=new CrossFileIndex(donorRoot,new[]{donor},token:stop.Token);}catch(OperationCanceledException){cancelled=true;}
        Check(cancelled,"donor construction cancellation");passed++;
        cancelled=false;
        try{donorIndex.HasMatching(donorBlock,stop.Token);}catch(OperationCanceledException){cancelled=true;}
        Check(cancelled,"donor matching cancellation");passed++;
    }
    Console.WriteLine("BOUNDED_DONOR_INDEX_PASS 11 cases");
    string unchangedPath=Path.Combine(root,"unchanged-no-write.bin");
    byte[] unchangedData=new byte[4096];new Random(72019).NextBytes(unchangedData);
    File.WriteAllBytes(unchangedPath,unchangedData);
    var unchangedBlock=new LowSpacePatch.Block(0,unchangedData.Length,SHA1.HashData(unchangedData));
    using(var noWrite=File.Open(unchangedPath,FileMode.Open,FileAccess.Read,FileShare.Read))
    {
        Check(LowSpacePatch.Prepare(noWrite,unchangedData.Length,new[]{unchangedBlock},new[]{unchangedBlock},default).Count==0,
            "unchanged file requires no writable handle");passed++;
        var absentBlock=unchangedBlock with{Hash=new byte[20]};
        Check(LowSpacePatch.Prepare(noWrite,unchangedData.Length,new[]{absentBlock},new[]{unchangedBlock},default).SequenceEqual(new[]{0}),
            "same-length missing chunk leaves file untouched during prepare");passed++;
    }
    Check(File.ReadAllBytes(unchangedPath).AsSpan().SequenceEqual(unchangedData),"no-op prepare preserves payload");passed++;
    using(var sequential=File.Open(unchangedPath,FileMode.Open,FileAccess.Read,FileShare.Read))
    {
        var first=new LowSpacePatch.Block(0,2048,SHA1.HashData(unchangedData.AsSpan(0,2048)));
        var second=new LowSpacePatch.Block(2048,2048,SHA1.HashData(unchangedData.AsSpan(2048,2048)));
        Check(LowSpacePatch.MatchesAtLength(sequential,first,0,4096)&&
            LowSpacePatch.MatchesAtLength(sequential,second,2048,4096)&&sequential.Position==4096,
            "sequential plan matches adjacent chunks");passed++;
        Check(!LowSpacePatch.MatchesAtLength(sequential,second,2049,4096)&&
            !LowSpacePatch.MatchesAtLength(sequential,second,0,1024),"known length bounds");passed++;
        Check(!LowSpacePatch.MatchesAtLength(sequential,second with{Hash=new byte[20]},2048,4096),
            "sequential plan still verifies hashes");passed++;
    }
    Console.WriteLine("SEQUENTIAL_PLAN_MATCH_PASS 3 cases");
    Console.WriteLine("NOOP_PREPARE_PASS 3 cases");
    Console.WriteLine($"PASS {passed}; target bytes={total}; fetched bytes={fetched}");
}
finally { Directory.Delete(root,true); }

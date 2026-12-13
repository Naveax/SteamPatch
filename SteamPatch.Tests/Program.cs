using System.Security.Cryptography;
using DepotDownloader;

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
    Check(LowSpacePatch.RequiredGrowth(100,120)==20,"growth"); passed++;
    Check(LowSpacePatch.RequiredGrowth(120,100)==0,"shrink"); passed++;
    Check(LowSpacePatch.RequiredGrowth(100,100,true)==100,"sparse conservative growth"); passed++;
    Check(LowSpacePatch.RequiredGrowth(0,300L*1024*1024*1024)==300L*1024*1024*1024,"64-bit growth"); passed++;
    Console.WriteLine($"PASS {passed}; target bytes={total}; fetched bytes={fetched}");
}
finally { Directory.Delete(root,true); }

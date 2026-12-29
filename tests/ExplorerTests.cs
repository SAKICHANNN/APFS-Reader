using Apfs.Core;
using Apfs.Mount;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
namespace Apfs.Tests;

internal static partial class Suite
{
    // These tests use local fixture images only. They make no mutation
    // attempts, need no elevation, and write no test data to the drive letters.
    internal static void ExplorerCases(string root)
    {
        static void Released(char letter)=>Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),
            "test mount was not fully released");
        string sample=Path.Combine(root,"sample");
        char ch=TemporaryLetter();
        using(var source=new ImageSource(Path.Combine(sample,"Dual.img")))
        {
            var parts=DiskLayout.Read(source);
            Require(parts.Count==2,"two independent containers");
            using var first=parts[0].Open(source);
            using var second=parts[1].Open(source);
            var one=Open(first);
            var two=Open(second);
            const string path="欢迎使用.txt";
            var a=one.ComputeHash(one.Find(path)!);
            var b=two.ComputeHash(two.Find(path)!);
            Require(a!=b,"different fixtures with identical paths");
            using var driveA=DriveMount.Start(one,ch);
            var spare=TemporaryLetter();
            Require(ch!=spare,"unique letter");
            using(var driveB=DriveMount.Start(two,spare))
            {
                driveA.Check();driveB.Check();
                Parallel.For(0,120,new ParallelOptions{MaxDegreeOfParallelism=4},i=>
                {
                    if((i&1)==0)Require(Digest(driveA.Root+path).Equals(a,StringComparison.OrdinalIgnoreCase),"first volume");
                    else Require(Digest(driveB.Root+path).Equals(b,StringComparison.OrdinalIgnoreCase),"second volume");
                });
                Require(driveA.Counters.Errors==0 && driveB.Counters.Errors==0,"independent mount status");
            }
            Released(spare);
            driveA.Check();
            Require(Digest(driveA.Root+path).Equals(a,StringComparison.OrdinalIgnoreCase),"other mount survives");
            Console.WriteLine("PASS  parallel same-name reads across two concurrent mounts and independent release");
        }
        Released(ch);

        using(var source=new ImageSource(Path.Combine(sample,"Crowded.apfs")))
        {
            var c=Open(source);
            var entries=c.Root.Children;
            Require(c.Stats.ReadableFiles==100_000 && !c.NeedsAttention && entries.Count==100_000,"large fixture");
            using var drive=DriveMount.Start(c,ch);
            var clock=Stopwatch.StartNew();
            var results=Directory.EnumerateFileSystemEntries(drive.Root,"*",new EnumerationOptions
                {AttributesToSkip=0,IgnoreInaccessible=false,BufferSize=4096});
            int seen=0;
            foreach(string item in results)
            {
                if(seen>=entries.Count || !item.AsSpan(3).SequenceEqual(entries[seen].Name))
                    throw new IOException("Mismatch at directory offset "+seen);
                seen++;
            }
            Require(seen==entries.Count,"enumeration count");
            double all=clock.Elapsed.TotalSeconds;
            clock.Restart();
            var files=Directory.EnumerateFiles(drive.Root,"*.DNG").Select(Path.GetFileName);
            Require(files.SequenceEqual(entries.Where(e=>e.Name.EndsWith(".dng",StringComparison.Ordinal))
                .Select(e=>e.Name),StringComparer.Ordinal),"case-insensitive Windows wildcard matching");
            string last=entries[^1].Name;
            Require(new FileInfo(drive.Root+last.ToUpperInvariant()) is {Exists:true,Length:0},"last entry by different case");
            Require(!File.Exists(drive.Root+"absent"),"negative lookup");
            Require(drive.Counters.Errors==0,"large directory I/O");
            Console.WriteLine($"PASS  {seen:N0} Windows names in {all:F2}s, exact order, 25,000 filtered in {clock.Elapsed.TotalSeconds:F2}s");
        }
        Released(ch);
        using(var source=new ImageSource(Path.Combine(root,"fixtures","large.img")))
        {
            const string known="80b5d502bd85aec3ca3f70fb29f81cb5682784a7f6ae46ddf6ea8bec407ccfc0";
            var c=Open(source);
            var entry=c.Find("yomomma.bin")!;
            using var drive=DriveMount.Start(c,ch);
            var clock=Stopwatch.StartNew();
            string path=drive.Root+entry.Name;
            using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1,FileOptions.SequentialScan))
            using(var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] block=new byte[1024*1024];
                for(int n;(n=stream.Read(block))!=0;)hash.AppendData(block,0,n);
                Require(stream.Position==512L<<20 && Convert.ToHexStringLower(hash.GetHashAndReset())==known,
                    "Windows sequential SHA-256");
                Require(drive.Counters.BytesRead>=512L<<20,"full data path");
                Console.WriteLine($"PASS  512 MiB sequential + SHA-256 in {clock.Elapsed.TotalSeconds:F3}s, {drive.Counters.Reads} provider calls");
            }
            using(var mapping=MemoryMappedFile.CreateFromFile(path,FileMode.Open,null,0,MemoryMappedFileAccess.Read))
            {
                byte[] want=new byte[8193],actual=new byte[8193];
                for(int i=0;i<96;i++)
                {
                    long offset=i==95?entry.Length-want.Length:i*5242879L+17;
                    c.Read(entry,offset,want);
                    using var view=mapping.CreateViewAccessor(offset,actual.Length,MemoryMappedFileAccess.Read);
                    Require(view.ReadArray(0,actual,0,actual.Length)==actual.Length && want.SequenceEqual(actual),
                        "memory-mapped Windows read "+i);
                }
            }
            Require(drive.Counters.Errors==0,"no Windows read errors");
            Console.WriteLine("PASS  96 unaligned read-only memory mappings vs direct APFS reads through EOF");
        }
        Released(ch);
        using(var synthetic=new BufferSource(File.ReadAllBytes(Path.Combine(sample,"Demo.apfs"))))
        {
            using var session=new Apfs.Reader.Session(synthetic,"test","in memory");
            var view=session.Inspect(session.Layout.Single());
            var current=session.Read(view,view.Selection.Volumes.Single());
            using var drive=session.Attach(ch);
            Require(Directory.GetFileSystemEntries(drive.Root).Length==4,"initial metadata listing");
            long reads=synthetic.Reads;
            var idle=Stopwatch.StartNew();
            var observed=new System.Collections.Concurrent.ConcurrentQueue<(long Position,int Length)>();
            synthetic.ReadTrace=(offset,length)=>
            {
                observed.Enqueue((offset,length));
                var methods=new StackTrace().GetFrames().Select(x=>x.GetMethod()).ToArray();
                string calls=string.Join(" ",methods
                    .Where(x=>x?.DeclaringType?.Namespace is "Apfs.Core" or "Apfs.Mount").Select(m=>m!.Name));
                string full=string.Join(" ",methods.Select(m=>(m?.DeclaringType?.Name??"?")+"."+m?.Name));
                Console.WriteLine($"STACK {idle.ElapsedMilliseconds} {full}");
                Console.WriteLine($"TRACE {idle.ElapsedMilliseconds} {offset}+{length} {calls}");
            };
            // The throttle interval is three seconds. An actual Windows client
            // may also enumerate the volume. Retain the full callback chain for
            // diagnosis and keep the strict idle assertion in either case.
            Thread.Sleep(10250);
            Require(Directory.Exists(drive.Root) && !File.Exists(drive.Root+"absent-idle-probe.tmp"),
                "root permission probe and nonexistent file lookup");
            Console.WriteLine("idle read delta "+(synthetic.Reads-reads));
            Require(synthetic.Reads==reads && observed.IsEmpty,"no periodic reads of an idle image");
            // Positive control. A fresh listing after the quiet interval must
            // actually validate this fixture's superblock and descriptor ring.
            Require(Directory.GetFileSystemEntries(drive.Root).Length==4,"explicit metadata listing");
            Require(synthetic.Reads==reads+2 && observed.SequenceEqual([(0L,4096),(4096L,32768)]),
                "metadata demand checks exactly the two stability ranges");
            Thread.Sleep(3250);
            Require(synthetic.Reads==reads+2 && observed.Count==2,"no automatic repeat after a listing");
            Console.WriteLine("PASS  requested listing checked both metadata ranges, no reads during either quiet period");
            drive.Check();
            synthetic.ChangeByteForTest(6*4096+80);
            bool denied=false;
            try{_ = Directory.GetFileSystemEntries(drive.Root+@"旅行手记");}
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException ||
                   ex is OperationCanceledException {CancellationToken.CanBeCanceled:false} && current.Faulted)
            {
                // Revoking the mount can abort a Windows IRP before the
                // callback's disconnected status reaches the enumerator.
                Console.WriteLine($"enumeration rejected {ex.GetType().Name} 0x{ex.HResult:X8}, reason {current.Failure}");
                denied=true;
            }
            Require(denied && current.Faulted && session.Failed &&
                current.Failure=="检测到新的写入或介质变化，已停止读取。","stale metadata request rejected for the injected cause");
            Released(ch);
            Require(SpinWait.SpinUntil(()=>!drive.IsMounted,4000),"revoked host closed");
            Reject<IOException>(()=>session.Plan([current.Root]),"no copy from stale view");
            Reject<IOException>(()=>session.Preview(view.Partition),"no version switch from failed view");
            Console.WriteLine("PASS  idle media unchanged until demand; metadata alone detected a descriptor change and revoked the drive");
        }
        Released(ch);
        Console.WriteLine("PASS  all Explorer integration mounts released");
    }
}

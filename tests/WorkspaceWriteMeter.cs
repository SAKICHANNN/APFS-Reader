using Apfs.Mount;
using Apfs.Reader;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    internal static void MeasureWorkspaceWrites(string root)
    {
        MountRuntime.Prepare();
        LimitCases.Measure(root);
    }

    static partial class LimitCases
    {
        // CPU and managed allocation only. The in-memory stream deliberately
        // omits physical latency. Every write still appends and seals a commit.
        internal static void Measure(string root)
        {
            string path=Path.GetFullPath(Path.Combine(root,"fixtures","case_sensitive.img"));
            Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))==Pin,"write meter fixture");
            using var session=Session.Image(path);
            var source=session.Read(session.Inspect(session.Layout.Single()).Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"write meter allocation");
            string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","meter-"+Guid.NewGuid().ToString("N"))).FullName;
            const int samples=80;
            byte[] data=new byte[Page];
            new Random(743).NextBytes(data);
            foreach(int count in new[]{256,65_536,131_072})
            {
                using var file=new MemoryLog(Path.Combine(dir,"start-"+count));
                using var log=new WorkspaceLog(file,Pin,true);
                var tree=new WorkspaceTree(source,log,()=>Free);
                var node=tree.Find(@"\empty")!;
                var map=new SortedDictionary<long,WorkspaceChunk>();
                for(int i=0;i<count;i++)map.Add(i,log.Append([5]));
                var initial=new WorkspaceData((long)count*Page,0,map);
                log.Commit(new WorkspaceManifest(First,[],[node.Info with{Data=initial}]).Encode());
                tree=new WorkspaceTree(source,log,()=>Free);
                node=tree.Find(node.Path)!;
                tree.Write(node,node.Length,data);
                long first=log.Generation;
                long[] elapsed=new long[samples];
                long start=GC.GetAllocatedBytesForCurrentThread();
                for(int i=0;i<samples;i++)
                {
                    long stamp=Stopwatch.GetTimestamp();
                    tree.Write(node,node.Length,data);
                    elapsed[i]=Stopwatch.GetTimestamp()-stamp;
                }
                long allocated=GC.GetAllocatedBytesForCurrentThread()-start;
                Require(log.Generation==first+samples && node.Info.Data!.BlockCount==count+samples+1 &&
                    log.Metadata!.AsSpan().SequenceEqual(new WorkspaceManifest(First,[],[node.Info]).Encode()),
                    "compare all encoded rows and preserve one seal per write");
                log.VerifyCommitted();
                var replay=tree.Replay(source);
                var item=replay.Find(node.Path)!;
                var read=new byte[Page];
                for(int i=0;i<=samples;i++)
                    Require(replay.Read(item,initial.Length+(long)i*Page,read)==Page && data.AsSpan().SequenceEqual(read),
                        "read every new page from the replay");
                Array.Sort(elapsed);
                double Milliseconds(int i)=>elapsed[i]*1000d/Stopwatch.Frequency;
                Console.WriteLine(FormattableString.Invariant($"METER rows={count} samples={samples} p50_ms={Milliseconds(samples/2):F3} p90_ms={Milliseconds(samples*9/10):F3} allocated_per_write={allocated/samples}"));
            }
            Require(Directory.GetFiles(dir).All(f=>new FileInfo(f).Length==0),"meter data stays in memory");
            Console.WriteLine("PASS  sequential 64 KiB writes, manifest comparison, exact commit count, replay and readback");
        }
    }
}

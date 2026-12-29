using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LocalAppendProfile(string root)
    {
        MountRuntime.Prepare();
        using var image=Fresh(4,[],static (_,_,_)=>throw new InvalidOperationException());
        var source=InspectFresh(image);
        string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","local-append-"+Guid.NewGuid().ToString("N"))).FullName;
        foreach(int size in new[]{65536,1<<20})LimitCases.LocalAppend(source,dir,size);
        Require(Directory.EnumerateFiles(dir).All(path=>new FileInfo(path).Length==0),
            "the append profile never materializes the large log");
    }

    static partial class LimitCases
    {
        // A one-byte record with implicit zeros in every 64 KiB page
        // exercises a full index without reserving a physical 16 GiB file.
        const long AppendStart=(16L<<30)+Page;

        static void SeedAppend(WorkspaceLog log)
        {
            var input=new SortedDictionary<long,WorkspaceChunk>();
            for(long i=0;i<AppendStart/Page;i++)input.Add(i,log.Append([5]));
            ulong t=WorkspaceTree.Now;
            var data=WorkspaceData.FromPages(AppendStart,0,input,true);
            var item=new WorkspaceContent(First,WorkspaceTree.Archive,t,t,t,t,data);
            var encoded=new WorkspaceManifest(First+1,[new(First,1,"video",false,false)],[item]).Encode();
            Require(WorkspaceManifest.IsWide(encoded),"large local append starts above the v2 block count");
            log.Commit(encoded);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void LocalAppend(Catalog source,string dir,int size)
        {
            const int count=260;
            const string name=@"\video";
            var data=new byte[size];
            new Random(903).NextBytes(data.AsSpan(0,Page));
            for(int i=Page;i<size;i+=Page)data.AsSpan(0,Page).CopyTo(data.AsSpan(i));
            string expected;
            MemoryLog frozen;
            using(var file=new MemoryLog(Path.Combine(dir,"append-"+size)))
            using(var log=new WorkspaceLog(file,Pin,true))
            {
                SeedAppend(log);
                log.StartFingerprint();
                var tree=new WorkspaceTree(source,log,()=>64L<<30);
                tree.Bind(LocalPolicy());
                var fs=new WorkspaceFileSystem(tree,83,new MountCounters(),e=>throw new Exception(e));
                Require(fs.Open(name,0,3,out var node,out var desc,out var initial,out _)==0 &&
                    initial.FileSize==AppendStart,"append open with original size");
                long prior=tree.StoredBytes;
                int snapshots=0;
                var pin=GCHandle.Alloc(data,GCHandleType.Pinned);
                var watch=Stopwatch.StartNew();
                try
                {
                    for(int i=0;i<count;i++)
                    {
                        long at=AppendStart+(long)i*size;
                        Stamp(data,at,size);
                        Require(fs.Write(node,desc,pin.AddrOfPinnedObject(),(ulong)at,(uint)size,false,false,
                            out uint sent,out var result)==0 && sent==size && result.FileSize==(ulong)(at+size),
                            "append write at "+at);
                        if(file.EndsInCheckpoint)snapshots++;
                    }
                    Require(fs.Flush(node,desc,out _)==0,"append flush");
                }
                finally
                {
                    watch.Stop();
                    pin.Free();
                    fs.Cleanup(node,desc,name,0);
                    fs.Close(node,desc);
                }
                long records=count*WorkspaceTree.AllocationCost((ulong)size,true).Bytes;
                long growth=tree.StoredBytes-prior;
                Require(tree.Generation==count+1 && growth>=records+count*8192L && !tree.Failed,
                    "one sealed generation per append");
                // Keep this a space regression test, independent of callback timings.
                long metadata=growth-records;
                Require(size==Page?snapshots==0 && metadata<=5L<<20:snapshots<=2 && metadata<=40L<<20,
                    "wide append metadata budget");
                expected=log.Fingerprint??throw new InvalidDataException("No final fingerprint.");
                frozen=file.FreezeTo(Path.Combine(dir,"frozen-"+size));
                Console.WriteLine($"APPEND {size} x {count}, data {size*count}, records {records}, metadata {growth-records}, "+
                    $"total {growth}, checkpoints {snapshots}, callbacks {watch.Elapsed.TotalSeconds:F2} s");
            }

            using(frozen)
            using(var cold=new WorkspaceLog(frozen,Pin,false))
            {
                cold.StartFingerprint();
                Require(cold.Fingerprint==expected && cold.Generation==count+1 && cold.RecoveredTailBytes==0,
                    "complete append history after closing writer");
                var tree=new WorkspaceTree(source,cold,()=>64L<<30);
                tree.Bind(LocalPolicy());
                var item=tree.Find(name)!;
                var actual=new byte[size];
                Require(item.Length==AppendStart+(long)count*size &&
                    tree.Read(item,AppendStart-Page,actual.AsSpan(0,Page))==Page &&
                    actual[0]==5 && !actual.AsSpan(1,Page-1).ContainsAnyExcept((byte)0),"original last page");
                for(int i=0;i<count;i++)
                {
                    long at=AppendStart+(long)i*size;
                    Stamp(data,at,size);
                    Require(tree.Read(item,at,actual)==size && data.AsSpan().SequenceEqual(actual),
                        "cold append read at "+at);
                }
                Require(tree.Read(item,item.Length,actual)==0 && !tree.Failed,"append EOF");
                Console.WriteLine($"PASS  {size*count} appended bytes, complete journal fingerprint, replay and EOF");
            }
        }
    }
}

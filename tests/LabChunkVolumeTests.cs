using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;
using static Apfs.Reader.Transactions.PublicationStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkVolumeTests(string output)
    {
        int before=count;
        foreach(int mib in new[]{192,512,1024,4096,16384,65536})
            ChunkVolumeCases.Cycle(mib,mib==4096?37:mib==192?85:9);
        ChunkVolumeCases.LargeTree();
        ChunkVolumeCases.Faults();
        ChunkVolumeCases.ChangedProvider();
        ChunkVolumeCases.Beyond32Bits();
        Console.WriteLine($"PASS  {count-before} integrated multi-chunk volume checks");
    }

    static partial class ChunkVolumeCases
    {
        const ulong T=FreshTime;
        const int B=4096;
        internal static ChunkVolume Create(int mib)=>ChunkVolume.Create(mib,
            new Guid("b0ecb916-a21e-44c8-bea7-70fb017384d0"),
            new Guid("659e52c7-c67d-48ab-89bd-3496aa1237cd"),"相册 Lab",T);

        static int Pattern(int version,long at,Span<byte> dest)
        {
            for(int i=0;i<dest.Length;i++)dest[i]=(byte)(((at+i)*37+version)%251);
            return dest.Length;
        }

        // Keep a directory and empty file. Rename and shrink a file in place,
        // then remove it and use a fresh ID when the name is used again.
        static ChunkItem[] Entries(int xid)
        {
            if(xid==1)return [];
            ulong t=T+1000*(ulong)xid;
            var rows=new List<ChunkItem>
            {
                new(16,2,"目录",0,null,T,t,t,T),
                new(17,2,"empty.txt",0,(_,_)=>throw new Exception("empty stream read"),T,T,T,T)
            };
            if(xid%5!=0)
            {
                int length=xid%3==0?17:65536+xid;
                rows.Add(new(18+(ulong)(xid/5),16,xid%2==0?"照片.raw":"改名.raw",length,
                    (at,dest)=>Pattern(xid,at,dest),T,t,t,T));
            }
            return rows.ToArray();
        }

        internal static ChunkVolume Next(ChunkVolume previous,int xid)=>
            previous.Next(T+(ulong)xid*1000,Entries(xid));

        internal static void Cycle(int mib,int last)
        {
            var current=Create(mib);
            try
            {
                Require(current.Verification is {LatestXid:1,Files:0,Checkpoints:1},"blank source");
                for(int xid=2;xid<=last;xid++)
                {
                    var next=Next(current,xid);
                    try
                    {
                        Require(next.Verification.LatestXid==xid && next.Verification.Mode==ChunkReadMode.Full &&
                            next.Verification.TotalBytes==next.Verification.ComparedBytes,"full retained window");
                        if(xid<=9 || xid==last || mib==4096 && xid is 17 or 18 or 19 ||
                            mib==192 && xid is 79 or 80 or 81)
                            Barriers(current,next);
                    }
                    catch{next.Dispose();throw;}
                    current.Dispose();
                    current=next;
                }
                Require(current.Verify(current.View)==current.Verification,"survives release of all preceding views");
                Console.WriteLine($"CYCLE  {mib} MiB XID {last} ranges {current.View.RangeCount}");
            }
            finally{current.Dispose();}
        }

        static void Barriers(ChunkVolume prior,ChunkVolume target)
        {
            // Apply to an independent sparse target. At each durability boundary
            // reboot the ordinary reader, resolve its newest checkpoint and
            // verify every path and byte against the fixture, not the compiler.
            var view=prior.View.Overlay(new Dictionary<int,byte[]>());
            var pending=new Dictionary<int,byte[]>();
            int barriers=0;
            long written=0;
            int Write(PublicationStage stage,long offset,ReadOnlySpan<byte> body)
            {
                if(offset%B!=0 || body.Length%B!=0 || body.Length==0)throw new Exception("unaligned");
                for(int i=0;i<body.Length;i+=B)
                    pending.Add(checked((int)((offset+i)/B)),body.Slice(i,B).ToArray());
                written+=body.Length;
                return body.Length;
            }
            int Read(PublicationStage stage,long offset,Span<byte> body)
            {
                view.Read(offset,body);
                return body.Length;
            }
            void Flush(PublicationStage stage)
            {
                Require((int)stage==++barriers,"ordered stages");
                var next=view.Overlay(pending);
                view.Dispose();
                view=next;
                pending.Clear();
                var box=new Container(view);
                int expected=(int)(stage<PublicationStage.Checkpoint?prior.Xid:target.Xid);
                Require(box.Latest.Xid==(ulong)expected,"old or new checkpoint at "+stage);
                var mounted=box.OpenBest();
                var tree=mounted.Read(mounted.Volumes.Single());
                var space=mounted.CheckSpace(tree);
                var rows=Entries(expected);
                var entries=tree.Root.Descendants().ToDictionary(e=>e.ObjectId);
                Require(space.Complete && space.Consistent && tree.Volume.Xid==(ulong)expected &&
                    !tree.Partial && !tree.Faulted && tree.Log.IsEmpty && entries.Count==rows.Length,
                    "intact latest tree after "+stage);
                foreach(var row in rows)
                {
                    var entry=entries[row.Id];
                    Require(entry.Parent?.ObjectId==row.Parent && entry.OriginalName==row.Name &&
                        entry.IsFolder==(row.Read==null) && entry.Length==row.Length,"path at "+stage);
                    if(row.Length==0)continue;
                    var bytes=new byte[row.Length];
                    var expectedBody=new byte[row.Length];
                    tree.Read(entry,0,bytes);
                    Pattern(expected,0,expectedBody);
                    Require(bytes.AsSpan().SequenceEqual(expectedBody),"whole file at "+stage);
                }
            }
            try
            {
                var sink=new ChunkSink(view.Length,Write,Flush,Read);
                long applied=target.Apply(sink);
                Require(barriers==7 && applied==written && pending.Count==0 &&
                    target.Verify(view)==target.Verification,"read back independently staged volume");
                if(target.Layout.MiB==192 && target.Xid==8)
                    Require(view.Sha256()==target.View.Sha256(),"entire target including unused ranges");
                Reject<InvalidOperationException>(()=>target.Apply(sink),"one-shot target");
            }
            finally{view.Dispose();}
        }

        internal static void LargeTree()
        {
            using var start=Create(192);
            var rows=Enumerable.Range(0,1536).Select(i=>new ChunkItem(
                (ulong)i+16,2,$"{i:0000}-"+new string('测',115),i+1,
                (at,dest)=>Pattern(i,at,dest),T,T,T,T)).ToArray();
            using var many=start.Next(T+100,rows);
            Require(many.Verification.Files==1536 && many.Verification.TotalBytes==1536*1537/2,
                "maximum count and names");
            using var empty=many.Next(T+200,[]);
            Require(empty.NextObjectId==1552 && empty.Verification.Files==1536,"keep prior tree after deletion");
            Reject<InvalidDataException>(()=>empty.Next(T+300,[rows[0]]),"retired object ID");
            using var again=empty.Next(T+300,[rows[0] with{Id=1552}]);
            Require(again.Verification.Files==1537 && again.NextObjectId==1553,"delete and recreate");
        }

        internal static void Faults()
        {
            using var start=Create(192);
            Reject<InvalidOperationException>(()=>start.Apply(null!),"blank image cannot be applied");
            Reject<InvalidDataException>(()=>start.Next(T,new[]{Entries(2)[1] with{Length=start.View.Length}}),
                "over limit");
            Reject<OperationCanceledException>(()=>start.Next(T,[],cancel:new(true)),"cancelled");
            var changed=Entries(2);
            changed[2]=changed[2] with{Read=(_,dest)=>dest.Length-1};
            Reject<EndOfStreamException>(()=>start.Next(T,changed),"short source");
            using var valid=Next(start,2);
            var target=new StageTarget(start.View.Length){Fault=Objects,ShortWrite=true};
            Reject<IOException>(()=>valid.Apply(target.New()),"abort on short target write");
            Require(target.Barriers.SequenceEqual(new[]{Retired,Payload}) &&
                valid.Verify(valid.View)==valid.Verification,"failed staging did not modify input");
            var stale=valid.View.Page(valid.Layout.VolumeStart(2));
            stale[7]^=1;
            using var broken=valid.View.Overlay(new Dictionary<int,byte[]>{{valid.Layout.VolumeStart(2),stale}});
            Reject<InvalidDataException>(()=>valid.Verify(broken),"changed file data");
            Reject<InvalidDataException>(()=>valid.Verify(start.View),"wrong predecessor");
            Require(start.Verify(start.View)==start.Verification,"immutable blank after refusals");
        }

        // The overlay and the expected body can share one backing stream.
        // If both drift together, comparing them again is not sufficient.
        internal static void ChangedProvider()
        {
            using var start=Create(192);
            int version=2;
            const int window=512*1024;
            int Read(long at,Span<byte> bytes)
            {
                Pattern(2,at,bytes);
                if(version!=2 && at<=window+123 && at+bytes.Length>window+123)
                    bytes[(int)(window+123-at)]^=1;
                return bytes.Length;
            }
            using var next=start.Next(T+1000,[
                new(16,2,"one",17,(offset,b)=>Pattern(2,offset,b),T,T,T,T),
                new(17,2,"two",window+155,Read,T,T,T,T)]);
            version=3;
            var target=new StageTarget(start.View.Length);
            Reject<InvalidDataException>(()=>next.Apply(target.New()),"refuse changed backing stream before publication");
            Require(target.Barriers.SequenceEqual([Retired]) &&
                target.Writes.Select(x=>x.Count).SequenceEqual([B,window]),
                "reject the changed tail before the first differing write");
            Reject<InvalidDataException>(()=>next.Verify(next.View),"recheck the original content identity");
            Reject<InvalidDataException>(()=>next.Next(T+2000,[]),"cannot inherit a changed checkpoint");
            version=2;
            Require(next.Verify(next.View)==next.Verification,"reproducible whole verification");
            var stable=new StageTarget(start.View.Length);
            stable.Complete(next.Apply(stable.New()));
            using var empty=next.Next(T+2000,[]);
            version=3;
            Reject<InvalidDataException>(()=>empty.Verify(empty.View),"retained file still bound after deletion");
        }

        internal static void Beyond32Bits()
        {
            using var start=Create(65536);
            long read=0;
            var offsets=new List<long>();
            int Read(long at,Span<byte> dest)
            {
                read+=dest.Length;
                if(read>65536)throw new Exception("unexpected unbounded read");
                offsets.Add(at);
                return Pattern(1,at,dest);
            }
            const long length=(1L<<32)+7777;
            using var big=start.Next(T+100,[new(16,2,"big.bin",length,Read,T,T,T,T)],ChunkReadMode.Sample);
            Require(big.Verification is {Mode:ChunkReadMode.Sample,TotalBytes:length,ComparedBytes:12288} &&
                read==2*12288 && offsets.SequenceEqual(new long[]{0,0,(length-B)/2,(length-B)/2,length-B,length-B}),
                "bounded sample across 4 GiB, one source and one reference read per window");
            Reject<InvalidOperationException>(()=>big.Apply(null!),"sample not publishable");
            Reject<InvalidDataException>(()=>big.Next(T+200,[]),"sample not promoted");
        }
    }
}

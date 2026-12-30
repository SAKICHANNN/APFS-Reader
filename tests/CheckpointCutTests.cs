using Apfs.Core;
using Apfs.Reader.Transactions;
using static Apfs.Reader.Transactions.PublicationStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void CheckpointCutTests()
    {
        int before=count;
        ChangedPageTests();
        ChunkVolumeCases.CutPrimary();
        ChunkVolumeCases.OpenCuts(192,1,9);
        ChunkVolumeCases.OpenCuts(4096,16,19);
        ChunkVolumeCases.OpenCuts(65536,3,4);
        Console.WriteLine($"PASS  {count-before} open checkpoint checks");
    }

    static partial class ChunkVolumeCases
    {
        internal static void CutPrimary()
        {
            using var start=Create(192);
            using var target=Next(start,2);
            var staged=new Dictionary<int,byte[]>();
            int Write(PublicationStage stage,long offset,ReadOnlySpan<byte> bytes)
            {
                for(int at=0;at<bytes.Length;at+=B)
                {
                    int block=checked((int)((offset+at)/B));
                    var page=start.View.Page(block);
                    int n=stage==Clean?512:B;
                    bytes.Slice(at,n).CopyTo(page);
                    staged.Add(block,page);
                }
                return bytes.Length;
            }
            int Read(PublicationStage stage,long offset,Span<byte> bytes)
            {
                using var view=start.View.Overlay(staged);
                view.Read(offset,bytes);
                return bytes.Length;
            }
            var disk=new ChunkSink(start.View.Length,Write,stage=>
            {
                if(stage==Clean)throw new IOException("power cut");
            },Read);
            try{target.Apply(disk);}
            catch(IOException e) when(e.Message=="power cut"){}
            using var reboot=start.View.Overlay(staged);
            Reject<InvalidDataException>(()=>new Container(reboot),"torn clean copy must not open");
            var session=new ChunkPrimary(start);
            Reject<InvalidDataException>(()=>session.Verify(target,reboot),"never hide a torn primary");
        }

        internal static void OpenCuts(int mib,int first,int last)
        {
            int cuts=0,newest=0,partial=0;
            var current=Create(mib);
            ChunkPageView? disk=null;
            try
            {
                for(int i=2;i<=first;i++)
                {
                    var next=Next(current,i);
                    current.Dispose();
                    current=next;
                }
                var primary=new ChunkPrimary(current);
                byte[] original=current.View.Page(0);
                disk=current.View.Overlay(new Dictionary<int,byte[]>());
                primary.Verify(current,disk);
                for(int xid=first+1;xid<=last;xid++)
                {
                    var target=Next(current,xid);
                    try
                    {
                        var pending=new Dictionary<int,byte[]>();
                        int barriers=0;
                        int Write(PublicationStage stage,long offset,ReadOnlySpan<byte> bytes)
                        {
                            Require(offset>=B && stage!=Clean,"preserve block zero during an open session");
                            for(int at=0;at<bytes.Length;at+=B)
                                pending.Add(checked((int)((offset+at)/B)),bytes.Slice(at,B).ToArray());
                            return bytes.Length;
                        }
                        int Read(PublicationStage stage,long offset,Span<byte> bytes)
                        {
                            disk.Read(offset,bytes);
                            return bytes.Length;
                        }
                        void Flush(PublicationStage stage)
                        {
                            Require((int)stage==++barriers && stage!=Clean,"ordered checkpoint barriers");
                            void Reboot(Dictionary<int,byte[]> pages)
                            {
                                using var crash=disk.Overlay(pages);
                                int expected=xid-1;
                                if(stage==PublicationStage.Checkpoint && crash.Page(target.Layout.Nx(xid)).AsSpan()
                                    .SequenceEqual(target.View.Page(target.Layout.Nx(xid))))expected=xid;
                                if(expected==xid)newest++;
                                if(CheckReboot(crash,expected))partial++;
                                cuts++;
                            }
                            CutBatch(disk,pending,stage,Reboot);
                            var next=disk.Overlay(pending);
                            disk.Dispose();
                            disk=next;
                            pending.Clear();
                        }
                        target.Apply(new ChunkSink(disk.Length,Write,Flush,Read,keepPrimary:true));
                        Require(barriers==6 && pending.Count==0 && disk.Page(0).AsSpan().SequenceEqual(original),
                            "fully staged checkpoint without rewriting block zero");
                        primary.Verify(target,disk);
                        Reject<InvalidDataException>(()=>target.Verify(disk),"not yet a clean publication");
                        using var final=disk.Overlay(new Dictionary<int,byte[]>{{0,target.View.Page(0)}});
                        Require(target.Verify(final)==target.Verification,"exact final image after clean copy");
                        Reject<InvalidDataException>(()=>primary.Verify(target,final),"even valid primary changes refused");
                    }
                    catch{target.Dispose();throw;}
                    current.Dispose();
                    current=target;
                }
                Require(cuts>newest && newest>=last-first && partial>0,"old, new and torn descriptor cuts covered");
                Console.WriteLine($"CUTS  {mib} MiB XID {first}..{last} reboots={cuts} new={newest} warnings={partial}");
            }
            finally{disk?.Dispose();current.Dispose();}
        }

        // Exercise every subset of changed descriptor sectors, including
        // out-of-order persistence. For bigger batches cut both forward
        // and reverse sector streams at every changed boundary.
        static void CutBatch(ChunkPageView before,Dictionary<int,byte[]> pending,
            PublicationStage stage,Action<Dictionary<int,byte[]>> reboot)
        {
            var changed=new List<(int Block,int Offset)>();
            foreach(var (block,page) in pending)
            {
                var prior=before.Page(block);
                for(int at=0;at<B;at+=512)
                    if(!prior.AsSpan(at,512).SequenceEqual(page.AsSpan(at,512)))changed.Add((block,at));
            }
            void Persist(Dictionary<int,byte[]> pages,(int block,int at) sector)
            {
                var (block,at)=sector;
                if(!pages.TryGetValue(block,out var page))pages.Add(block,page=before.Page(block));
                pending[block].AsSpan(at,512).CopyTo(page.AsSpan(at));
            }
            if(stage is Retired or Map or PublicationStage.Checkpoint)
            {
                Require(changed.Count<=8,"single descriptor");
                for(int mask=0;mask<(1<<changed.Count);mask++)
                {
                    var subset=new Dictionary<int,byte[]>();
                    for(int i=0;i<changed.Count;i++)if((mask&(1<<i))!=0)Persist(subset,changed[i]);
                    reboot(subset);
                }
                return;
            }
            foreach(bool reverse in new[]{false,true})
            {
                var subset=new Dictionary<int,byte[]>();
                if(reverse)changed.Reverse();
                else reboot(subset);
                for(int i=0;i<changed.Count-(reverse?1:0);i++)
                {
                    Persist(subset,changed[i]);
                    reboot(subset);
                }
            }
        }

        static bool CheckReboot(ChunkPageView disk,int expected)
        {
            var box=new Container(disk);
            Require(box.Latest.Xid==(ulong)expected,"only an intact checkpoint may become current");
            var mount=box.OpenBest();
            var tree=mount.Read(mount.Volumes.Single());
            var space=mount.CheckSpace(tree);
            var entries=tree.Root.Descendants().ToDictionary(e=>e.ObjectId);
            var rows=Entries(expected);
            Require(tree.Volume.Xid==(ulong)expected && !tree.Faulted && space.Complete && space.Consistent &&
                entries.Count==rows.Length,"intact allocations, root and version at cut");
            foreach(var row in rows)
            {
                var node=entries[row.Id];
                Require(node.OriginalName==row.Name && node.Parent?.ObjectId==row.Parent &&
                    node.Length==row.Length && node.IsFolder==(row.Read==null),"complete path and length");
                if(row.Length==0)continue;
                var actual=new byte[row.Length];
                var expectedBody=new byte[row.Length];
                tree.Read(node,0,actual);
                Pattern(expected,0,expectedBody);
                Require(actual.AsSpan().SequenceEqual(expectedBody),"no mixed file contents");
            }
            return !box.Log.IsEmpty;
        }
    }
}

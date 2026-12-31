using Apfs.Core;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Tests;

internal static partial class Suite
{
    static byte[] ExistingBody(int version,int length)=>
        Enumerable.Range(0,length).Select(i=>unchecked((byte)(i*73+version*41))).ToArray();

    static void PublishedHistory(byte[] image,ulong latest,Dictionary<ulong,byte[]> expected,string[] aliases)
    {
        using var file=new BufferSource(image);
        var box=new Container(file);
        Require(box.Log.IsEmpty && box.Latest.Xid==latest,"discover latest complete generation");
        foreach(var (version,data) in expected)
        {
            var view=box.Inspect(box.Checkpoints.Single(cp=>cp.Xid==version));
            var tree=view.Read(view.Volumes.Single());
            Require(!tree.Partial && !tree.Faulted && tree.VolumeSpace.Consistent &&
                tree.Allocations is {Complete:true,Shared:0,Conflicts:0} &&
                view.CheckSpace(tree) is {Complete:true,Consistent:true},"reopen retained allocation");
            foreach(string name in aliases)
                Require(Contents(tree,name).AsSpan().SequenceEqual(data),"retained alias "+name);
        }
    }

    static int ExistingLength(int i)=>(i%7) switch
        {0=>0,1=>1,2=>4095,3=>4096,4=>4097,5=>8193,_=>17*4096+111};

    public static void ExistingPublishTests()
    {
        const int B=4096;
        int start=count;
        string[] links=["hardlink","dir/file"];
        foreach(bool fold in new[]{false,true})
        {
            var seed=ExistingFixture(fold);
            byte[] image=seed;
            using var file=new BufferSource(seed);
            var original=Contents(Open(file),links[0]);
            var history=new Dictionary<ulong,byte[]>{{3,original},{4,original}};
            int minFree=1024;
            for(int i=5;i<=26;i++)
            {
                ulong xid=(ulong)i;
                var view=new ExistingVolume(image);
                minFree=Math.Min(view.FreePages,minFree);
                int size=ExistingLength(i);
                byte[] data=ExistingBody(i,size);
                var write=new ExistingVolume.Revision(view,20,data,ExistingStamp+xid*1000);
                history[xid]=data.ToArray();
                data.AsSpan().Fill(255);
                var change=new Publication(write);
                Reject<InvalidDataException>(()=>new Publication(write),"no duplicate publication");
                Require(change.Snapshot(PublicationStage.Blank).AsSpan().SequenceEqual(image),"input immutable");
                var next=change.Snapshot(PublicationStage.Clean);
                int root=change.Pages(PublicationStage.Checkpoint).Single();
                Require(ReadUInt64LittleEndian(next.AsSpan(16))==xid &&
                    ReadUInt64LittleEndian(next.AsSpan(B*root+16))==xid,"both superblocks committed");
                int[] targets=Enum.GetValues<PublicationStage>().SelectMany(change.Pages).Distinct().ToArray();
                Require(change.Pages(PublicationStage.Payload).Length==(size+B-1)/B &&
                    change.Pages(PublicationStage.Space).Length==7 && change.Pages(PublicationStage.Map).Length==1 &&
                    change.Pages(PublicationStage.Clean).SequenceEqual(new[]{0}),"bounded stage writes");
                for(int index=0;index<1024;index++)
                    if(!targets.Contains(index))
                        Require(image.AsSpan(index*B,B).SequenceEqual(next.AsSpan(index*B,B)),"outside staged targets");

                foreach(var stage in Enum.GetValues<PublicationStage>())
                {
                    if(i is not (5 or 6 or 15 or 18 or 21 or 26) && stage!=PublicationStage.Clean)continue;
                    var cut=change.Snapshot(stage);
                    bool published=stage>=PublicationStage.Checkpoint;
                    if(stage<PublicationStage.Clean)
                        Require(cut.AsSpan(0,B).SequenceEqual(image.AsSpan(0,B)),"clean header last");
                    PublishedHistory(cut,published?xid:xid-1,
                        history.Where(k=>published || k.Key!=xid).ToDictionary(),links);
                }
                history.Remove(xid-2);
                image=next;
            }
            Require(ExistingFixture(fold).AsSpan().SequenceEqual(seed),"fixed source preserved");
            var updated=new ExistingVolume(image);
            var empty=new Publication(new ExistingVolume.Revision(updated,18,[2,4,6],ExistingStamp+50_000));
            var filled=empty.Snapshot(PublicationStage.Clean);
            PublishedHistory(filled,27,new(){{26,[]},{27,[2,4,6]}},["empty"]);
            PublishedHistory(filled,27,history,links);
            Reject<InvalidDataException>(()=>new Publication(
                new ExistingVolume.Revision(updated,20,new byte[(updated.FreePages-1)*B],ExistingStamp+50_000)),
                "retained data, metadata or reserve would not fit");
            using var cancel=new CancellationTokenSource();
            var draft=new ExistingVolume.Revision(updated,20,[1],ExistingStamp+50_000,cancel.Token);
            cancel.Cancel();
            Reject<OperationCanceledException>(()=>new Publication(draft),"cancel before publication");
            Console.WriteLine($"PUBLISH  {updated.Names} XID 4..27 minFree={minFree} blocks");
        }

        var initial=new VolumeTransaction(4,[new(2,"long",new byte[8193])]);
        var generated=new ExistingVolume(initial.Snapshot(PublicationStage.Clean));
        var alternative=new Publication(new ExistingVolume.Revision(generated,16,[3,1,4],ExistingStamp));
        PublishedHistory(alternative.Snapshot(PublicationStage.Clean),3,new(){{2,new byte[8193]},{3,[3,1,4]}},["long"]);
        Console.WriteLine($"PASS  {count-start} existing image publication checks");
    }
}

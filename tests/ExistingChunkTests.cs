using Apfs.Core;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;
using Revision=Apfs.Reader.Transactions.ExistingVolume.Revision;

namespace Apfs.Tests;

internal static partial class Suite
{
    static ChunkPageView GeneratedBase(ChunkLayout g)=>
        ChunkPageView.Blank(g,Guid.NewGuid(),Guid.NewGuid(),"Generated",ExistingStamp-10000);

    static void CheckChunkRejections(ChunkLayout g,ChunkPageView blank)
    {
        int last=g.Cibs-1,end=40+32*g.CibEntries(last);
        void Bad(int block,int offset,ulong value,string label,bool seal=true)
        {
            var page=blank.Page(block);
            WriteUInt64LittleEndian(page.AsSpan(offset),value);
            if(seal)FixtureChecksum(page);
            using var changed=blank.Overlay(new Dictionary<int,byte[]>{{block,page}});
            Reject<InvalidDataException>(()=>ExistingVolume.InspectGenerated(changed),label);
        }
        Bad(g.Cib(1,last),end,1,"nonzero unused index tail");
        Bad(g.Cib(1,last),end-24,0,"last chunk starts at block zero");
        Bad(g.Cib(1,last),end-8,(ulong)g.Bitmap(1,0),"repeated bitmap");
        Bad(g.DataStart+1,384+8*last,(ulong)g.Cib(1,0),"repeated chunk index");
        Bad(g.Slot(1),4088,1,"unexplained internal bit",false);
        Bad(g.Bitmap(1,0),4088,1,"unexplained main bit",false);
    }

    static void CheckChunkStages(Revision.Publication change,int xid)
    {
        foreach(var stage in Enum.GetValues<PublicationStage>())
        {
            using var image=change.ViewAt(stage);
            int version=stage>=PublicationStage.Checkpoint?xid:xid-1;
            var box=new Container(image);
            Require(box.Latest.Xid==(ulong)version && box.Log.IsEmpty,"generation at "+stage);
            var selected=box.Inspect(box.Latest);
            var tree=selected.Read(selected.Volumes.Single());
            Require(selected.CheckSpace(tree).Consistent,"space at "+stage);
            if(version>1)Require(Contents(tree,"sample.bin").SequenceEqual(ExistingBody(version,version*1457)),
                "contents at "+stage);
            else Require(tree.Find("sample.bin")==null,"no premature data");
        }
    }

    // Import a ring from a separate compiler. At XID 7 it has user
    // data in the fourth index group, well beyond 32-bit byte offsets.
    static void DistantAllocation()
    {
        var g=ChunkLayout.For(65536);
        var data=ExistingBody(7,12188);
        int Read(long offset,Span<byte> output)
        {
            data.AsSpan((int)offset,output.Length).CopyTo(output);
            return output.Length;
        }
        var volume=ChunkVolume.Create(g.MiB,Guid.NewGuid(),Guid.NewGuid(),"Distant",ExistingStamp-10000);
        try
        {
            for(int i=2;i<=7;i++)
            {
                var next=volume.Next(ExistingStamp+(ulong)i*1000,
                    [new(16,2,"distant.bin",data.Length,Read,ExistingStamp,ExistingStamp,ExistingStamp,ExistingStamp)]);
                volume.Dispose();
                volume=next;
            }
            var view=ExistingVolume.InspectGenerated(volume.View);
            int first=g.VolumeStart(7);
            Require((long)first*4096>48L<<30 && view.DataPages==3 && !view.Available(first) &&
                Contents(view.View,"distant.bin").SequenceEqual(data),"far chunk allocated");
            var patch=data.ToArray();
            patch[5000]^=1;
            var revision=new Revision(view,16,patch,ExistingStamp+8000);
            Require(revision.PayloadPages.Length==1 && revision.RetiredData.SequenceEqual([first+1]),
                "retain both distant neighbors");
            var saved=new Revision.Publication(revision);
            var current=saved.Verified;
            Require(Contents(current.View,"distant.bin").SequenceEqual(patch) &&
                Contents(view.View,"distant.bin").SequenceEqual(data),"high offsets and old generation");
            var drop=Revision.Delete(current,new(16,2,"distant.bin"),ExistingStamp+9000);
            current=new Revision.Publication(drop).Verified;
            for(int i=10;i<=12;i++)
            {
                Require(!current.Available(first),"deferred far page");
                var add=Revision.Create(current,[new(2,"small"+i,new byte[]{1})],ExistingStamp+(ulong)i*1000);
                var published=new Revision.Publication(add);
                current=published.Verified;
                if(i==12)Require(published.Pages(PublicationStage.Space).Length==6+g.Cibs,
                    "release last distant bitmap");
            }
            Require(current.Available(first) && current.View.Find("distant.bin")==null,"reclaim far page");
        }
        finally{volume.Dispose();}
    }

    public static void ExistingChunkTests()
    {
        int start=count;
        foreach(int mib in new[]{192,512,1024,4096,16384,65536})
        {
            var g=ChunkLayout.For(mib);
            using var blank=GeneratedBase(g);
            if(g.Cibs>1)CheckChunkRejections(g,blank);
            var seed=ExistingVolume.InspectGenerated(blank);
            Require(seed.Length==g.Length && seed.BlockCount==g.Blocks && seed.ReservedPages==g.Catalog &&
                seed.FreePages==g.InitialFree && seed.DataPages==0 && seed.NextFileId==16,"multiple chunk inventory");
            int last=mib switch{192=>19,4096=>38,_=>6};
            var view=seed;
            for(int i=2;i<=last;i++)
            {
                ulong stamp=ExistingStamp+1000*(ulong)i;
                byte[] body=ExistingBody(i,i*1457);
                var edit=i==2?Revision.Create(view,[new(2,"sample.bin",body)],stamp):
                    new Revision(view,16,body,stamp);
                var change=new Revision.Publication(edit);
                if(i==2 || i==last || g.DescriptorCount==35 && g.Nx(i)==1)CheckChunkStages(change,i);
                var next=change.Verified;
                Require(next.Checkpoint.Block==g.Nx(i) && next.Checkpoint.Xid==(ulong)i &&
                    next.PreviousXid==(ulong)i-1 && next.Length==g.Length,"ring identity");
                Require(change.Pages(PublicationStage.Space).Length==6+g.Cibs &&
                    change.Pages(PublicationStage.Map).Single()==g.Map(i),"allocation rotation");
                Require(Contents(next.View,"sample.bin").SequenceEqual(body),"new contents");
                if(i>2)Require(Contents(view.View,"sample.bin").SequenceEqual(ExistingBody(i-1,(i-1)*1457)),
                    "predecessor is immutable");
                using var opened=change.ViewAt(PublicationStage.Clean);
                var box=new Container(opened);
                Require(box.Log.IsEmpty && box.Checkpoints.Count==Math.Min(i,3) && box.Latest.Xid==(ulong)i,
                    "retained generations and clean primary");
                foreach(var cp in box.Checkpoints)
                {
                    var selected=box.Inspect(cp);
                    var catalog=selected.Read(selected.Volumes.Single());
                    var review=selected.CheckSpace(catalog);
                    Require(review.Consistent && review.Groups==g.Cibs && review.Chunks==g.Chunks &&
                        review.Maps==1,"chunk review");
                    int version=(int)cp.Xid;
                    if(version>1)Require(Contents(catalog,"sample.bin").SequenceEqual(ExistingBody(version,version*1457)),
                        "retained bytes");
                    else Require(catalog.Find("sample.bin")==null,"empty initial generation");
                }
                if(i==2)Reject<InvalidDataException>(()=>change.Snapshot(PublicationStage.Clean),"deny dense snapshot");
                view=next;
            }
            Require(seed.View.Find("sample.bin")==null && blank.RangeCount==0,"blank base immutable");
            Console.WriteLine($"CHUNKS  {mib} MiB XID 1..{last}, {g.Chunks} chunks in {g.Cibs} groups");
        }
        DistantAllocation();
        Console.WriteLine($"PASS  {count-start} existing multi-chunk checks");
    }
}

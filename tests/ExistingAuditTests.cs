using Apfs.Reader.Transactions;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;
using Target=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication.Target;
using Stage=Apfs.Reader.Transactions.PublicationStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class AuditStore(ChunkPageView source)
    {
        internal long ReadBytes,Written;
        internal readonly HashSet<int> Checked=[];
        internal readonly Dictionary<int,byte[]> Updated=[];
        internal long Flip=-1;
        internal bool DamagePayload;

        internal void Reset()
        {
            ReadBytes=Written=0;
            Checked.Clear();
        }
        internal Target Start(ExistingVolume model)=>new(model,source.Length,Write,_=>{},Read);

        int Read(Stage stage,long offset,Span<byte> bytes)
        {
            source.Read(offset,bytes);
            foreach(var (page,data) in Updated)
            {
                long at=(long)page*4096-offset;
                if(at>=bytes.Length || at<=-4096)continue;
                int start=(int)Math.Max(0,at),end=(int)Math.Min(at+4096,bytes.Length);
                if(end>start)data.AsSpan((int)(start-at),end-start).CopyTo(bytes[start..end]);
            }
            ReadBytes+=bytes.Length;
            if(offset%(1<<20)==0 && bytes.Length==1<<20)Checked.Add((int)(offset>>20));
            if(Flip>=offset && Flip<offset+bytes.Length)bytes[(int)(Flip-offset)]^=1;
            return bytes.Length;
        }
        int Write(Stage stage,long offset,ReadOnlySpan<byte> bytes)
        {
            int page=checked((int)(offset/4096));
            for(int at=0;at<bytes.Length;at+=4096)Updated[page+at/4096]=bytes.Slice(at,4096).ToArray();
            if(DamagePayload && stage==Stage.Payload)Updated[page][17]^=1;
            Written+=bytes.Length;
            return bytes.Length;
        }
    }

    public static void ExistingAuditTests()
    {
        int start=count;
        const int size=192;
        var g=ChunkLayout.For(size);
        var body=ExistingBody(7,9001);
        int Read(long at,Span<byte> bytes)
        {
            body.AsSpan((int)at,bytes.Length).CopyTo(bytes);
            return bytes.Length;
        }
        var volume=ChunkVolume.Create(size,Guid.NewGuid(),Guid.NewGuid(),"Window test",ExistingStamp-10000);
        try
        {
            for(int i=2;i<=7;i++)
            {
                var next=volume.Next(ExistingStamp+(ulong)i*1000,
                    [new(16,2,"clip",body.Length,Read,ExistingStamp,ExistingStamp,ExistingStamp,ExistingStamp)]);
                volume.Dispose();
                volume=next;
            }
            var model=ExistingVolume.InspectGenerated(volume.View);
            var store=new AuditStore(volume.View);
            var target=store.Start(model);
            Require(store.Checked.Count==size && store.Written==0,"full opening proof");
            store.Reset();
            target.Inspect(model);
            long unchanged=store.ReadBytes;
            Require(store.Written==0 && unchanged<16<<20,"bounded read-only inspection");
            void Coverage(ExistingVolume view)
            {
                for(int i=0;i<size;i++)
                    if(!store.Checked.Contains(i))
                        Require(Enumerable.Range(i*256,256).All(view.Available),
                            "only wholly free windows may be skipped");
                Require(store.Checked.Contains(0) && store.Checked.Contains(size-1),"both ends always checked");
            }
            Coverage(model);
            var idle=store.Checked.ToHashSet();
            store.Reset();
            target.Inspect(model);
            Require(store.Checked.Except(idle).Any(),"rotation covers more than one spare region");

            var edited=body.ToArray();
            edited[5001]^=1;
            var nextPlan=new Publication(new(model,16,edited,ExistingStamp+8000));
            store.Reset();
            target.Advance(nextPlan);
            Console.WriteLine($"AUDIT  {size} MiB idle-read={unchanged} patch-read={store.ReadBytes} "+
                $"patch-write={store.Written} windows={store.Checked.Count}");
            Require(nextPlan.Pages(Stage.Payload).Length==1 && store.Written is >0 and <(128<<10),
                "one changed data page and bounded metadata");
            Require(store.ReadBytes<32<<20 && store.Updated.Keys.All(block=>store.Checked.Contains(block/256)),
                "bounded transfer checks all proposed pages");
            Coverage(model);
            Coverage(nextPlan.Verified);
            store.Reset();
            target.Finish(nextPlan.Verified);
            Require(store.Checked.Count==size && store.Written==4096,"full drain proof");
            store.Reset();
            target.VerifyFinished(nextPlan.Verified);
            Require(store.Checked.Count==size && store.Written==0,"full release proof");

            foreach(int xid in new[]{4,5,6,7})
            {
                int block=g.VolumeStart(xid);
                Require(!model.Available(block),"test targets a protected allocation at "+xid);
                var fault=new AuditStore(volume.View);
                var attempt=fault.Start(model);
                fault.Reset();
                fault.Flip=block*4096+89;
                Reject<InvalidDataException>(()=>attempt.Advance(nextPlan),"retained or live payload changed");
                Require(fault.Written==0,"changed history stops before the first write");
            }
            var spare=new AuditStore(volume.View);
            var untouched=spare.Start(model);
            spare.Reset();
            int skipped=Enumerable.Range(1,size-2).First(i=>!idle.Contains(i));
            spare.Flip=(skipped<<20)+19;
            untouched.Inspect(model);
            Require(!spare.Checked.Contains(skipped),"separate a free-space fault from protected data");
            Reject<InvalidDataException>(()=>untouched.Finish(model),"drain checks even untouched free space");
            Require(spare.Written==0,"failed full scan cannot write block zero");
        }
        finally{volume.Dispose();}
        Console.WriteLine($"PASS  {count-start} active window checks");
    }
}

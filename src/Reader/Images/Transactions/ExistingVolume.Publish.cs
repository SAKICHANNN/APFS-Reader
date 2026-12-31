using Apfs.Core;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        // A publication is a validated sequence of private page images. A
        // descriptor may be retired and later reused, in that order. Old
        // file data and both retained checkpoints are never staged targets.
        readonly List<(PublicationStage Stage,int At,byte[] Bytes)> writes=[];
        DeferredRun[] released=[];
        int ReleaseCount=>released.Sum(r=>r.Count);
        readonly HashSet<int> staged=[];
        int publishing;

        internal sealed partial class Publication
        {
            readonly Revision plan;
            internal ExistingVolume Verified {get;}
            internal Publication(Revision plan)
            {
                this.plan=plan;
                plan.Build();
                Verified=plan.Verify(plan.source.image.Apply(plan.writes,PublicationStage.Clean,
                    records:plan.records));
            }

            internal ExistingVolume Previous=>plan.source;
            internal (PublicationStage Stage,int Block)[] Transfers()=>
                plan.writes.Select(w=>(w.Stage,w.At)).ToArray();

            internal int[] Pages(PublicationStage stage)=>
                plan.writes.Where(p=>p.Stage==stage).Select(p=>p.At).ToArray();

            ExistingVolume.Pages ReadAt(PublicationStage stage)
            {
                Need(Enum.IsDefined(stage),"unknown publication stage");
                return stage==PublicationStage.Clean?Verified.image:plan.source.image.Apply(plan.writes,stage);
            }

            internal ISource ViewAt(PublicationStage stage)=>ReadAt(stage);
            internal byte[] Snapshot(PublicationStage stage)=>ReadAt(stage).ToArray();
        }

        static void Seal(Span<byte> page)=>W64(page,0,ImageTree.Checksum(page));

        static bool Protected(ExistingVolume view,int at)
        {
            var a=view.allocation;
            if(at>=a.First)return a.Live(at);
            return at==view.Checkpoint.Block || at==a.Map || at==a.Manager || at==a.Reaper ||
                at==a.InternalRoot || at==a.MainRoot || at==a.Slot || Array.BinarySearch(a.PoolPages,at)>=0;
        }

        void Stage(PublicationStage stage,int at,byte[] data)
        {
            cancel.ThrowIfCancellationRequested();
            Need(at>=0 && at<source.BlockCount && data.Length==B &&
                (writes.Count==0 || writes[^1].Stage<=stage),"staging range or order");
            Need(!Protected(source,at) && (source.prior==null || !Protected(source.prior,at)),
                "stage would modify a retained object");
            if(stage==PublicationStage.Retired)
                Need(at!=0 && source.retired.Contains(at) && !data.AsSpan().ContainsAnyExcept((byte)0),
                    "retire only expired descriptors");
            else
            {
                Need((stage==PublicationStage.Clean)==(at==0) && staged.Add(at),"duplicate stage target");
                if(stage is PublicationStage.Payload or PublicationStage.Objects)
                    Need(source.Available(at) && allocated.Contains(at),"unreserved new block");
                else Need(at<source.ReservedPages,"metadata outside reserved area");
            }
            writes.Add((stage,at,data));
        }

        void Build()
        {
            Need(Interlocked.Exchange(ref publishing,1)==0,"revision already consumed");
            cancel.ThrowIfCancellationRequested();
            foreach(int index in source.retired)Stage(PublicationStage.Retired,index,new byte[B]);
            foreach(var (index,data) in payload)Stage(PublicationStage.Payload,index,data);
            released=Retirements();
            var (map,high)=Objects();
            Need(allocated.All(staged.Contains),"unstaged allocation");
            Rotate(map,high);
        }

        static void SameTree(ImageTree expected,ImageTree actual)
        {
            var a=expected.Records;
            var b=actual.Records;
            Need(a.Length==b.Length && a.Zip(b).All(pair=>
                pair.First.Key.AsSpan().SequenceEqual(pair.Second.Key) &&
                pair.First.Value.AsSpan().SequenceEqual(pair.Second.Value)),"published record changed");
        }

        ExistingVolume Verify(Pages output,CancellationToken retry=default)
        {
            cancel.ThrowIfCancellationRequested();
            retry.ThrowIfCancellationRequested();
            using var combined=retry.CanBeCanceled && cancel.CanBeCanceled
                ?CancellationTokenSource.CreateLinkedTokenSource(cancel,retry):null;
            var work=combined?.Token??(retry.CanBeCanceled?retry:cancel);
            var next=new ExistingVolume(output,false,work);
            Need(next.Checkpoint.Xid==xid && next.PreviousXid==source.Checkpoint.Xid &&
                next.NextFileId==nextFile && next.Volume.FileCount==files && next.Volume.DirectoryCount==folders &&
                next.Volume.Uuid==source.Volume.Uuid && next.Volume.Id==source.Volume.Id &&
                next.Volume.SnapshotTree==source.Volume.SnapshotTree && next.Names==source.Names &&
                next.Volume.AllocatedBlocks==source.Volume.AllocatedBlocks+
                    (ulong)(allocated.Count-next.containerPages)-(ulong)(ReleaseCount-source.containerPages),
                "published volume identity or allocation delta");
            SameTree(PlanCatalog(),next.Catalog);
            VerifyTags(next);
            SameTree(PlanReferences(),next.References);
            foreach(var (index,data) in payload)Need(next.Page(index).SequenceEqual(data),"payload readback");
            Need(next.allocation.Main.Runs.Where(r=>r.Xid==xid).SequenceEqual(released),"incorrect retirement");
            int retirement=0;
            foreach(int n in allocated)Need(next.allocation.Live(n),"missing allocation");
            for(int n=source.ReservedPages;n<source.BlockCount;n++)
            {
                if((n&0xFFFF)==0)work.ThrowIfCancellationRequested();
                if(!source.allocation.Held[n] && !next.allocation.Held[n])continue;
                bool live=next.allocation.Live(n);
                bool before=source.allocation.Live(n);
                while(retirement<released.Length && released[retirement].Start+released[retirement].Count<=n)
                    retirement++;
                bool removedHere=retirement<released.Length && released[retirement].Start<=n;
                Need(live==(allocated.Contains(n) || before && !removedHere),"unexpected live page");
            }
            work.ThrowIfCancellationRequested();
            return next;
        }
    }
}

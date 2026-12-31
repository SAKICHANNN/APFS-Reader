using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // A pinned journal can supply changed pages on demand. Detached byte
    // plans keep the smaller private-memory ceiling at every capacity.
    const int PrivatePayload=128<<20;
    internal static long JournalLimit(long bytes)=>bytes switch
    {
        >=16L<<30=>2L<<30,
        >=4L<<30=>512<<20,
        >=1L<<30=>256<<20,
        _=>PrivatePayload
    };

    // Restoring a checked journal collapses multiple active checkpoints
    // into one transaction. It can use a second window of changed data.
    internal static long ReplayLimit(long bytes)=>2*JournalLimit(bytes);

    // A free bit alone is insufficient. Only pages also free in
    // the retained view may be allocated by this transaction.
    // Reserve the current metadata footprint and tree growth.
    internal long EditBudget()=>CapacityFor(JournalLimit(Length));

    long CapacityFor(long limit)
    {
        int pages=0;
        for(int i=ReservedPages;i<BlockCount;i++)
            if(Available(i))pages++;
        // Keep the publisher's floor in addition to metadata. A
        // full write can be followed by truncation and further
        // metadata-only versions before retired pages are reusable
        // in both views. Never spend their expected release early.
        int reserve=checked(MinimumFreePages+4*(objects.Count+8));
        return Math.Clamp(pages-reserve,0,limit/B)*B;
    }

    internal sealed partial class Revision
    {
        long remainingData;

        // Use the same validated old map for the metadata preview and
        // the saved change. Inherited holes do not consume capacity. At
        // most all old real pages plus every changed window can be live
        // in the new version. The bound never exceeds the full file size.
        void ChargeStream(List<Extent> previous,WorkspaceData? before,WorkspaceData after)
        {
            long bytes=after.Length;
            if(before!=null && previous.Any(r=>r.First==0))
            {
                long backed=previous.Where(r=>r.First!=0).Sum(r=>(long)r.Count*B);
                long changed=WindowCharge(before,after,bytes,0,0);
                bytes=Math.Min(bytes,checked(backed+changed));
            }
            Need(bytes>=0 && bytes<=remainingData,"edited payload exceeds capacity");
            remainingData-=bytes;
        }
    }

    internal sealed partial class Editor
    {
        sealed partial class Admission
        {
            // BindNames creates a fresh dictionary at each publication.
            // Keep this one for the lifetime of the original-image journal.
            readonly Dictionary<ulong,Binding> opening=editor.accepted;
            readonly long replayBudget=editor.original.CapacityFor(ReplayLimit(editor.original.Length));
            ExistingVolume? basis;
            long budget;

            long Budget()
            {
                var model=editor.current;
                if(ReferenceEquals(basis,model))return budget;
                budget=model.EditBudget();
                basis=model;
                return budget;
            }

            // A successful flush replenishes the active window only. Recovery
            // always starts from the first image, even after repeated flushes.
            public long AfterCheckpoint(WorkspaceManifest manifest)=>
                allowChange!=null && !allowChange()?0:Math.Min(Budget(),Against(opening,replayBudget,manifest));

            long Remaining(WorkspaceManifest candidate,WorkspaceContent? update=null,
                long length=0,long offset=0,int count=0)
            {
                long left=Against(editor.accepted,Budget(),candidate,update,length,offset,count);
                if(ReferenceEquals(opening,editor.accepted))return left;
                return Math.Min(left,Against(opening,replayBudget,candidate,update,length,offset,count));
            }

            // Upper bound changed data at journal-window granularity.
            // Charge each shared stream once. The writer compares individual
            // pages again, so a real save may use fewer pages. The final tree
            // planner remains authoritative for metadata and fragmentation.
            long Against(Dictionary<ulong,Binding> priorNames,long left,WorkspaceManifest candidate,
                WorkspaceContent? update=null,long length=0,long offset=0,int count=0)
            {
                foreach(var name in candidate.Names)
                    if(!name.Deleted && (!priorNames.TryGetValue(name.Key,out var before) ||
                        before.Parent!=name.Parent || before.Name!=name.Name))left-=B;
                if(left<0)throw WorkspaceRefused.Full();
                foreach(var item in candidate.Contents)
                {
                    if(item.Key==update?.Key)continue;
                    Hint(item);
                    if(item.Data!=null)Charge(item,item.Data.Length,0,0);
                }
                if(update!=null)
                {
                    Hint(update);
                    Charge(update,length,offset,count);
                }
                if(left<0)throw WorkspaceRefused.Full();
                return left;

                // A new name already has a page allowance. Reserve one
                // for an additional inline record on an existing inode.
                void Hint(WorkspaceContent info)
                {
                    if((info.Attributes&WindowsFileHints.Mask)!=0 &&
                        priorNames.TryGetValue(info.Key,out var before) &&
                        (before.Info.Attributes&WindowsFileHints.Mask)==0)left-=B;
                }

                void Charge(WorkspaceContent item,long size,long start,int changed)
                {
                    if(size<0 || size>CapacityBytes || start<0 || changed<0 || start>size-changed)
                        throw WorkspaceRefused.Full();
                    var data=item.Data!;
                    var prior=priorNames.GetValueOrDefault(item.Key)?.Info.Data;
                    if(changed==0 && size==data.Length && ReferenceEquals(prior,data))return;
                    left-=WindowCharge(prior,data,size,start,changed);
                    if(left<0)throw WorkspaceRefused.Full();
                }
            }
        }
    }
}

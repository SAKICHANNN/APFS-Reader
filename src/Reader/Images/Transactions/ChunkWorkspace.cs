using Apfs.Mount;
using Apfs.Core;

namespace Apfs.Reader.Transactions;

// Hold the dispatcher lock across capture and acceptance. The
// caller pins the original blank and exclusive append-only log, and serializes
// captures against log I/O. Retained extents need the same log open until
// every dependent page view has been released. No mutable Node or tree is
// captured by a provider. An old provider remains valid after later commits.
internal sealed partial class ChunkWorkspace
{
    const ulong First=WorkspaceTree.FirstNew,IdMask=(1UL<<60)-1;
    readonly WorkspaceLog log;
    readonly ReopenSource.ChunkContinuation? history;
    readonly Guid volume;
    readonly long capacity;
    readonly Dictionary<ulong,(ulong Id,bool Folder)> ids;
    readonly ChunkItem[] items;

    internal ChunkItem[] Items=>items.ToArray();
    internal WorkspaceReceipt Receipt {get;}
    internal long Generation=>Receipt.Generation;
    internal ulong NextKey {get;}
    internal ulong NextObjectId {get;}

    ChunkWorkspace(WorkspaceLog log,Catalog blank,WorkspaceReceipt receipt,ulong nextKey,ulong nextObjectId,
        Dictionary<ulong,(ulong Id,bool Folder)> ids,ChunkItem[] items,
        ReopenSource.ChunkContinuation? history)
    {
        this.history=history;
        this.log=log;
        volume=blank.Volume.Uuid;
        capacity=blank.Capacity;
        Receipt=receipt;
        NextKey=nextKey;
        NextObjectId=nextObjectId;
        this.ids=ids;
        this.items=items;
    }

    static void Need(bool ok,string why)
    {
        if(!ok)throw new InvalidDataException("APFS multi-chunk workspace: "+why);
    }

    // The owner has already verified that the opened source is its freshly
    // created canonical blank image. Recheck the session and exact identity.
    internal static ChunkWorkspace Capture(ChunkLayout layout,Session session,WorkspaceTree tree,
        WorkspaceFileGuard guard,ChunkWorkspace? prior=null,CancellationToken cancel=default,bool fileFlush=false,
        NativeVolumes.PreparationMeter? meter=null)
    {
        var view=session.Active;
        void Current()
        {
            cancel.ThrowIfCancellationRequested();
            Need(session.Device==null && session.Mount==null && !session.Failed &&
                session.Catalog==tree.Catalog && session.Active==view && session.Layout.Count==1 &&
                session.ImageFileBytes==layout.Length && view!=null && view.Partition.Start==0 &&
                view.Partition.Length==layout.Length && view.Container.Latest.Xid==1 &&
                view.Selection.Checkpoint.Xid==1 && view.Selection.Volumes.Count==1,"not the original blank session");
        }
        Current();
        string source=session.WorkspaceIdentity(cancel,meter?.Source(true));
        Current();
        var result=CaptureVerified(layout,tree.Catalog,source,tree,guard,prior,cancel,fileFlush);
        Current();
        return result;
    }

    // Also usable with an in-memory FreshImage fixture. The caller must have
    // authenticated both the empty catalog and the matching source identity
    // independently. An identity copied out of the journal is not sufficient.
    internal static ChunkWorkspace CaptureVerified(ChunkLayout layout,Catalog blank,string verifiedSourceId,
        WorkspaceTree tree,ICommittedJournal guard,ChunkWorkspace? prior=null,
        CancellationToken cancel=default,bool fileFlush=false)
        =>CaptureCore(layout,blank,verifiedSourceId,tree,guard,prior,cancel,fileFlush,null);

    static ChunkWorkspace CaptureCore(ChunkLayout layout,Catalog basis,string verifiedSourceId,
        WorkspaceTree tree,ICommittedJournal guard,ChunkWorkspace? prior,CancellationToken cancel,
        bool fileFlush,ReopenSource.ChunkContinuation? history)
    {
        var log=tree.CommittedLog;
        void Current()
        {
            cancel.ThrowIfCancellationRequested();
            Need(tree.Catalog==basis && basis.Capacity==layout.Length && (history!=null || basis.Root.Children.Count==0) &&
                !tree.Failed && log.RecoveredTailBytes==0 && guard.PartialPath.Length==0 &&
                log.Owns(guard.Stream) && guard.Stream.CanWrite &&
                log.SourceIdentity.Equals(verifiedSourceId,StringComparison.OrdinalIgnoreCase),
                "foreign, unexpected, recovered or unavailable input");
            WorkspaceProjection.Healthy(basis,(ulong)(history?.Receipt.Xid??1));
        }
        Current();
        log.StartFingerprint(cancel);
        var digest=log.Fingerprint??throw new InvalidDataException("No complete workspace revision.");
        var receipt=new WorkspaceReceipt(log.SourceIdentity,log.Generation,log.FileBytes,digest);
        if(prior!=null)
            Need(prior.history==history && prior.log==log && prior.volume==basis.Volume.Uuid && prior.capacity==layout.Length &&
                (prior.Receipt==receipt || prior.Generation<receipt.Generation && prior.Receipt.Bytes<receipt.Bytes),
                "workspace fork, rollback or foreign predecessor");

        var manifest=log.Metadata is {} bytes?WorkspaceManifest.Decode(bytes):new WorkspaceManifest(First,[],[]);
        ulong floor=prior?.NextKey??First;
        Need(manifest.NextKey>=floor,"workspace key rollback");
        if(history!=null && prior==null)
            Need(receipt.Generation==0 && receipt.Bytes==4096 && log.Metadata==null,
                "continuation requires a newly created empty journal");
        try
        {
            if(history==null)new BlankVolumeAdmission(layout.PayloadPages).Check(manifest);
            else new ContinuationAdmission(layout.PayloadPages,tree).Check(manifest);
        }
        catch(WorkspaceRefused ex){throw new InvalidDataException("Unsupported volume revision.",ex);}
        var saved=new WorkspaceTree(basis,log,static ()=>0,cancel);
        var nodes=WorkspaceProjection.Compare(tree,saved,cancel,fileFlush,history!=null);
        var root=saved.Root.Info;
        Need(root.Attributes==WorkspaceTree.Directory && basis.Root.CreatedUtc is {} creation &&
            basis.Root.AccessedUtc is {} access && root.Creation==(ulong)creation.ToFileTimeUtc() &&
            root.Access==(ulong)access.ToFileTimeUtc() && root.Write==root.Change &&
            (history!=null || nodes.Count==manifest.Names.Length),"root metadata or namespace mismatch");

        // Reserve IDs before resolving parents. A pre-existing file can have
        // moved into a later-created directory. Deleted keys stay retired.
        var ids=new Dictionary<ulong,(ulong Id,bool Folder)>{{1,(2,true)}};
        ulong next=prior?.NextObjectId??history?.Previous.NextObjectId??16;
        var originals=new HashSet<ulong>();
        foreach(var node in nodes.OrderBy(n=>n.Key))
        {
            cancel.ThrowIfCancellationRequested();
            if(node.Body.Source is {} source)
            {
                ulong id=source.ObjectId;
                Need(history!=null && node.Key is >1 and <First && id>=16 && id<next && originals.Add(id) &&
                    (prior==null || prior.ids.TryGetValue(node.Key,out var kept) && kept==(id,node.Folder)),
                    "retired or foreign source object");
                ids.Add(node.Key,(id,node.Folder));
                continue;
            }
            Need(node.Key>=First && node.Key<manifest.NextKey,"foreign workspace key");
            if(prior!=null && prior.ids.TryGetValue(node.Key,out var old))
            {
                Need(old.Folder==node.Folder,"object type changed");
                ids.Add(node.Key,old);
            }
            else
            {
                Need(node.Key>=floor && next<IdMask,"retired key or exhausted IDs");
                ids.Add(node.Key,(next++,node.Folder));
            }
        }
        var rows=new ChunkItem[nodes.Count];
        for(int index=0;index<nodes.Count;index++)
        {
            cancel.ThrowIfCancellationRequested();
            var node=nodes[index];
            var info=node.Info;
            ChunkPageRead? read=null;
            if(info.Data is {} data)
            {
                var source=node.Body.Source;
                Need(!node.Folder && data.SourceLimit>=0 && data.SourceLimit<=data.Length &&
                    data.SourceLimit<=(source?.Length??0),"invalid inherited data range");
                foreach(var block in data.PageIndex.Values)
                {
                    cancel.ThrowIfCancellationRequested();
                    Need(block.Offset<=receipt.Bytes-(WorkspaceData.LogPages(block.Length)+2)*4096,
                        "block outside captured revision");
                }
                read=new Payload(log,data,receipt,source==null?null:new SourceBody(basis,source).Read).Read;
            }
            var inode=node.Body.Source?.Inode;
            rows[index]=new(ids[node.Key].Id,ids[node.Parent!.Key].Id,node.Name,node.Length,read,
                WorkspaceProjection.Time(info.Creation,inode?.Created),WorkspaceProjection.Time(info.Write,inode?.Modified),
                WorkspaceProjection.Time(info.Change,inode?.Changed),WorkspaceProjection.Time(info.Access,inode?.Accessed));
        }
        Current();
        Need(WorkspaceReceipt.Capture(log,guard.Stream,verifiedSourceId,digest,cancel)==receipt,
            "journal changed during capture");
        WorkspaceProjection.Compare(tree,saved,cancel,fileFlush,history!=null);
        Current();
        Need(log.Generation==receipt.Generation && log.FileBytes==receipt.Bytes && log.Fingerprint==digest,
            "revision changed after replay");
        return new(log,basis,receipt,manifest.NextKey,next,ids,rows,history);
    }

    sealed class SourceBody(Catalog catalog,Entry entry)
    {
        internal void Read(long offset,Span<byte> output)
        {
            Need(!catalog.Faulted && !catalog.NeedsAttention && entry.Readable && offset>=0 &&
                offset<=entry.Length-output.Length,"predecessor extent unavailable");
            catalog.Read(entry,offset,output);
        }
    }

    // A separate type prevents a closure over a live tree, guard, prior
    // snapshot, cancellation token, or the rest of the directory traversal.
    sealed class Payload(WorkspaceLog log,WorkspaceData data,WorkspaceReceipt receipt,WorkspaceBaseRead? source)
    {
        void Ready()=>Need(!log.Faulted && log.Generation>=receipt.Generation && log.FileBytes>=receipt.Bytes,
            "workspace no longer available");
        internal int Read(long offset,Span<byte> destination)
        {
            try
            {
                Ready();
                if(offset<0 || offset>data.Length-destination.Length)throw new ArgumentOutOfRangeException(nameof(offset));
                int n=data.Read(log,source,offset,destination);
                Need(n==destination.Length,"short payload read");
                Ready();
                return n;
            }
            catch
            {
                destination.Clear();
                throw;
            }
        }
    }
}

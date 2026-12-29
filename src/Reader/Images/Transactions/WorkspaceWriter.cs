using Apfs.Mount;

namespace Apfs.Reader.Transactions;

// The caller owns the session and exclusive journal and
// must hold the workspace dispatcher lock across Prepare, durable publication,
// independent full-image readback and Accept. Our gate serializes plan state;
// it cannot lock out writers acting directly on the dispatcher's tree.
internal sealed class WorkspaceWriter
{
    readonly object gate=new();
    readonly VolumeOrigin origin,output;
    readonly bool separate;
    readonly ulong sourceXid;
    readonly Session session;
    readonly View view;
    readonly WorkspaceTree tree;
    readonly WorkspaceFileGuard guard;
    readonly WorkspaceLog log;
    readonly string blank,outputBlank;
    readonly long size;

    // Only accepted revisions determine the next inode allocation. Pending
    // state has no aliases to mutable nodes, payloads or the caller's batches.
    sealed record Revision(VolumeTransaction Plan,WorkspaceReceipt Receipt,Dictionary<ulong,ulong> Ids,ulong NextKey,bool AllowPending);
    Revision? accepted,pending;
    WorkspaceReceipt observed;

    // This is the journal generation covered by Current. Several edits can
    // commit to a single APFS XID. A new instance has no accepted history.
    internal long Generation {get{lock(gate)return accepted?.Receipt.Generation??0;}}
    internal VolumeTransaction? Current {get{lock(gate)return accepted?.Plan;}}

    internal WorkspaceWriter(VolumeOrigin origin,Session session,WorkspaceTree tree,WorkspaceFileGuard guard,
        VolumeOrigin? destination=null,CancellationToken cancel=default,
        ReopenSource.Continuation? continuation=null)
    {
        this.origin=VolumeOrigin.Checked(origin);
        var predecessor=continuation?.Predecessor;
        sourceXid=(ulong)(predecessor?.Generation??1);
        Need(predecessor==null || destination==null && origin==predecessor.Origin && sourceXid>=2,
            "cannot mix an existing history with a fresh volume");
        separate=destination!=null;
        output=VolumeOrigin.Checked(destination??origin);
        Need(!separate || output.MiB==origin.MiB && output.Label==origin.Label &&
            output.Created==origin.Created && output.Container!=origin.Container && output.Container!=origin.Volume &&
            output.Volume!=origin.Volume && output.Volume!=origin.Container,"independent destination identity");
        cancel.ThrowIfCancellationRequested();
        this.session=session;
        this.tree=tree;
        this.guard=guard;
        log=tree.CommittedLog;
        view=session.Active??throw new InvalidDataException("APFS writer: no active view.");
        size=(long)origin.MiB<<20;
        Context();
        blank=predecessor?.FinalSha256??VolumeTransaction.BlankSha256(origin);
        outputBlank=separate?VolumeTransaction.BlankSha256(output):blank;
        log.StartFingerprint(cancel);
        observed=Capture(cancel);
        if(predecessor!=null)
        {
            // Authenticate the original tree against the bound, empty log.
            // The workspace uses breadth-first keys, not APFS object IDs.
            Need(observed.Generation==0 && observed.Bytes==4096 && log.Metadata==null,
                "history continuation requires a fresh journal");
            var saved=new WorkspaceTree(tree.Catalog,log,()=>0,cancel);
            var nodes=WorkspaceProjection.Compare(tree,saved,cancel);
            var ids=new Dictionary<ulong,ulong>{{tree.Root.Key,2}};
            var seen=new HashSet<ulong>();
            foreach(var n in nodes)
            {
                cancel.ThrowIfCancellationRequested();
                var id=n.Body.Source?.ObjectId??0;
                Need(n.Key<WorkspaceTree.FirstNew && id>=16 && id<predecessor.NextObjectId &&
                    seen.Add(id) && ids.TryAdd(n.Key,id),"invalid predecessor identity");
            }
            accepted=new(predecessor,observed,ids,WorkspaceTree.FirstNew,false);
        }
    }

    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("APFS writer: "+reason);
    }

    void Context()
    {
        var c=tree.Catalog;
        Need(!session.Failed && session.Mount==null && session.Device==null && session.Active==view &&
            session.Catalog==c && session.Layout.Count==1 && session.ImageFileBytes==size &&
            view.Partition.Start==0 && view.Partition.Length==size && c.Capacity==size &&
            view.Selection.Volumes.Count==1 && view.Container.Latest.Xid==sourceXid &&
            view.Selection.Checkpoint.Xid==sourceXid && (sourceXid>1 || c.Root.Children.Count==0) &&
            WorkspaceProjection.Matches(origin,view.Container,c),"expected the original source session");
        WorkspaceProjection.Healthy(c,sourceXid);
        Need(!tree.Failed && guard.PartialPath.Length==0 && log.Owns(guard.Stream) &&
            guard.Stream.CanWrite && log.RecoveredTailBytes==0,
            "foreign, recovered or unavailable journal");
    }

    void Stable(WorkspaceReceipt receipt)
    {
        Context();
        Need(tree.Generation==receipt.Generation && tree.StoredBytes==receipt.Bytes &&
            log.Fingerprint==receipt.Sha256,"workspace changed or fingerprint lost");
    }

    WorkspaceReceipt Capture(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Context();
        long generation=tree.Generation,length=tree.StoredBytes;
        var fingerprint=log.Fingerprint??throw new InvalidDataException("APFS writer: missing complete fingerprint.");
        string source=session.WorkspaceIdentity(cancel);
        Need(session.ImageCheck is {} check && check.StoredBytes==size &&
            blank.Equals(check.StoredSha256,StringComparison.OrdinalIgnoreCase),"wrong canonical source");
        var receipt=WorkspaceReceipt.Capture(log,guard.Stream,source,fingerprint,cancel);
        Need(receipt.Generation==generation && receipt.Bytes==length,"journal changed during capture");
        Stable(receipt);
        return receipt;
    }

    internal VolumeTransaction? Prepare(CancellationToken cancel=default,bool fileFlush=false)
    {
        lock(gate)
        {
            // Even a cancelled replacement must not authorize an old plan.
            pending=null;
            var before=Capture(cancel);
            Need(before==observed || before.SourceId==observed.SourceId &&
                before.Generation>observed.Generation && before.Bytes>observed.Bytes,"journal rollback or fork");
            var saved=new WorkspaceTree(tree.Catalog,log,()=>0,cancel);
            bool pendingAllowed=(separate || sourceXid>1) && fileFlush;
            var nodes=WorkspaceProjection.Compare(tree,saved,cancel,pendingAllowed,sourceXid>1);
            if(before.Generation==(accepted?.Receipt.Generation??0))
            {
                Stable(before);
                cancel.ThrowIfCancellationRequested();
                return null;
            }

            ulong floor=accepted?.NextKey??WorkspaceTree.FirstNew;
            var manifest=WorkspaceManifest.Decode(log.Metadata??throw new InvalidDataException("No committed manifest."));
            Need(manifest.NextKey>=floor,"workspace key rollback");
            var previous=accepted?.Plan;
            ulong next=previous?.NextObjectId??16;
            var ids=new Dictionary<ulong,ulong>{{saved.Root.Key,2}};
            foreach(var node in nodes.OrderBy(n=>n.Key))
            {
                cancel.ThrowIfCancellationRequested();
                if(node.Body.Source is {} original)
                {
                    if(sourceXid==1 || node.Key>=WorkspaceTree.FirstNew || accepted==null ||
                        !accepted.Ids.TryGetValue(node.Key,out ulong savedId) || savedId!=original.ObjectId)
                        throw new InvalidDataException("APFS writer: retired or foreign base object.");
                    ids.Add(node.Key,savedId);
                    continue;
                }
                Need(node.Key>=WorkspaceTree.FirstNew && node.Key<manifest.NextKey,"unexpected workspace key");
                if(accepted!=null && accepted.Ids.TryGetValue(node.Key,out ulong id))ids.Add(node.Key,id);
                else
                {
                    Need(node.Key>=floor && next<(1UL<<60)-1,"retired key or exhausted object IDs");
                    ids.Add(node.Key,checked(next++));
                }
            }

            var entries=WorkspaceProjection.Describe(saved,nodes,ids,size,cancel);
            // A fresh output has new UUIDs. Only a verified continuation
            // keeps the original UUIDs and advances its allocator and XID.
            ulong? modified=separate || sourceXid>1?Math.Max(previous?.Modified??output.Created,
                checked((ulong)(DateTime.UtcNow-DateTime.UnixEpoch).Ticks*100)):null;
            var plan=previous!=null?previous.Next(entries,modified):separate?
                VolumeTransaction.StartVolume(output,entries,modified):VolumeTransaction.Start(output,entries);
            Need(plan.Origin==output && plan.ExpectedSize==size && plan.NextObjectId==next &&
                plan.Generation==(previous?.Generation??1)+1 && plan.PreviousSha256==(previous?.FinalSha256??outputBlank),
                "unexpected plan lineage");
            WorkspaceProjection.Verify(plan,entries,cancel);
            WorkspaceProjection.Compare(tree,saved,cancel,pendingAllowed,sourceXid>1);
            Need(before==Capture(cancel),"changed journal or source");
            cancel.ThrowIfCancellationRequested();
            pending=new(plan,before,ids,manifest.NextKey,pendingAllowed);
            observed=before;
            return plan;
        }
    }

    internal void Accept(VolumeTransaction plan,string verifiedFinalSha256)
    {
        lock(gate)
        {
            var candidate=pending;
            if(candidate==null || !ReferenceEquals(candidate.Plan,plan))
                throw new InvalidDataException("APFS writer: foreign or superseded plan.");
            Need(plan.FinalSha256.Equals(verifiedFinalSha256,StringComparison.OrdinalIgnoreCase),
                "readback does not match complete plan");
            Need(Capture(default)==candidate.Receipt,"stale workspace generation");
            var saved=new WorkspaceTree(tree.Catalog,log,()=>0);
            WorkspaceProjection.Compare(tree,saved,default,candidate.AllowPending,sourceXid>1);
            Stable(candidate.Receipt);
            accepted=candidate;
            pending=null;
        }
    }
}

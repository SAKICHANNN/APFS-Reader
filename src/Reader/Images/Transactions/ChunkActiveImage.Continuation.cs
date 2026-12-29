using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

internal sealed partial class ChunkActiveImage
{
    readonly ReopenSource.ChunkContinuation? continuation;

    // The worker holds both source leases. Only the freshly created stage
    // can be written, and it must start as an exact copy of this publication.
    internal ChunkActiveImage(string path,Session session,WorkspaceTree tree,WorkspaceFileGuard guard,
        ReopenSource.ChunkContinuation predecessor,CancellationToken cancel,
        NativeVolumes.PreparationMeter? meter=null)
    {
        cancel.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(predecessor);
        predecessor.Lease.RequireEditableCopy();
        continuation=predecessor;
        var p=predecessor.Receipt;
        this.session=session;
        this.tree=tree;
        this.guard=guard;
        volume=predecessor.Previous;
        view=session.Active??throw new InvalidDataException("未选择已核对的来源镜像。");
        Name=Path.GetFileName(path);
        ContainerId=p.ContainerId;
        Volume=p.VolumeId;
        seed=new(volume.Layout,ContainerId,Volume,p.Label,tree.Catalog.Root.Inode!.Created.Word,p.Sha256);
        Need(volume.Xid==p.Xid && volume.Xid>=2 && volume.Layout.Length==p.Bytes &&
            tree.Generation==0 && tree.Catalog.Volume.Xid==(ulong)p.Xid);
        tree.BindContinuation(new ContinuationAdmission(volume.Layout.PayloadPages,tree));
        var snapshot=Capture(false,cancel,meter);
        Need(snapshot.Generation==0 && snapshot.NextObjectId==volume.NextObjectId);
        file=FreshImageFile.StartChunkContinuation(path,predecessor,out current,cancel,meter);
        try
        {
            state=new(p.Xid,0,file.Sha256);
            Need(state.Sha256.Equals(seed.Sha256,StringComparison.OrdinalIgnoreCase));
            Stable(snapshot,cancel);
            accepted=snapshot;
        }
        catch{current.Dispose();file.Dispose();throw;}
    }

    internal override string? HistoryForPublication()
    {
        lock(gate)
        {
            Need(!failed && !closed && drained && !published);
            if(state.Xid is <=VolumeTransaction.LastReplayableXid or int.MaxValue)return null;
            Need(volume.Xid==state.Xid && state.Sha256==file.Sha256 &&
                current.Length==volume.Layout.Length && state.Generation==accepted?.Generation);
            // An idle continuation conveys the exact old receipt. All new
            // credentials refer to the sealed NTFS output, not an open view.
            var key=state.Generation==0?continuation?.InputHistoryKey:volume.HistoryKey(state.Sha256);
            Need(ChunkVolume.MatchesHistoryKey(key,state.Xid,current.Length,state.Sha256));
            return key;
        }
    }
}

using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ChunkWorkspace
{
    internal static ChunkWorkspace CaptureHistory(ReopenSource.ChunkContinuation history,Session session,
        WorkspaceTree tree,WorkspaceFileGuard guard,ChunkWorkspace? prior,CancellationToken cancel,bool fileFlush,
        NativeVolumes.PreparationMeter? meter=null)
    {
        cancel.ThrowIfCancellationRequested();
        history.Lease.RequireEditableCopy();
        var p=history.Receipt;
        var view=session.Active;
        var layout=history.Previous.Layout;
        void Current()
        {
            cancel.ThrowIfCancellationRequested();
            Need(!session.Failed && session.Device==null && session.Mount==null && session.Active==view &&
                session.Catalog==tree.Catalog && view!=null && session.Layout is [{Start:0,SectorSize:0} part] &&
                view.Partition==part && part.Length==layout.Length && layout.Length==p.Bytes &&
                session.ImageFileBytes==p.Bytes && view.Container.Uuid==p.ContainerId &&
                view.Selection.Volumes is [var only] && only==tree.Catalog.Volume &&
                only.Name==p.Label && only.Uuid==p.VolumeId && only.Xid==(ulong)p.Xid &&
                view.Container.Latest.Xid==only.Xid && view.Selection.Checkpoint.Xid==only.Xid &&
                !view.Selection.Historical && tree.AdmissionSpace is {} space &&
                space.CapacityBytes==(long)layout.PayloadPages*ChunkLayout.BlockSize,
                "not the authenticated multi-chunk session");
        }
        Current();
        // A normal file flush can reuse the pinned initial binding. Both
        // final captures must validate the source and independently replay
        // the journal after all Windows handles have been drained.
        string identity;
        if(fileFlush && prior!=null)identity=prior.Receipt.SourceId;
        else
        {
            identity=session.WorkspaceIdentity(cancel,meter?.Source(true));
            history.Lease.Verify(cancel);
        }
        Current();
        Need(session.ImageCheck is {} check && check.StoredBytes==p.Bytes &&
            check.StoredSha256.Equals(p.Sha256,StringComparison.OrdinalIgnoreCase),
            "multi-chunk source digest changed");
        var result=CaptureCore(layout,tree.Catalog,identity,tree,guard,prior,cancel,fileFlush,history);
        Current();
        return result;
    }
}

using Apfs.Core;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

public sealed partial class Session
{
    // The dispatcher and writer hold independent read-only handles. Bind
    // the actual catalog used for file dispatch to the independently read
    // source, including its unused space and Windows name projection.
    internal Catalog BindExisting(string path,ExistingVolume.SourceBinding binding,CancellationToken cancel)
    {
        lock(gate)
        {
            EnsureCanChange();
            cancel.ThrowIfCancellationRequested();
            var volume=binding.Source;
            if(source is not ImageSource file || file.PathName!=path || !file.SameFile ||
                file.Length!=binding.StoredBytes || Layout.Count!=1 || Active is not {} view ||
                !ReferenceEquals(view.Partition,Layout[0]) || view.Selection.Historical ||
                view.Selection.Checkpoint.Xid!=volume.Checkpoint.Xid ||
                view.Selection.Checkpoint.Block!=volume.Checkpoint.Block ||
                ImageCheck is not {} proof || proof.StoredBytes!=file.Length ||
                !binding.StoredSha256.Equals(proof.StoredSha256,StringComparison.OrdinalIgnoreCase) ||
                Catalog is not {} tree || tree.Snapshot!=null || tree.Historical || tree.NeedsAttention ||
                tree.SpaceReview is not {Consistent:true} || !tree.VolumeSpace.Consistent ||
                !ReferenceEquals(view.Selection.Space,tree.Space) || view.Selection.Volumes.Count!=1 ||
                !ReferenceEquals(view.Selection.Volumes[0],tree.Volume) || tree.Volume.Uuid!=volume.Volume.Uuid ||
                (binding.SourceDisk is {} disk?
                    DiskWorkspaceIdentity(disk,view.Partition,view.Container,tree,binding.StoredSha256,cancel):
                    FlatWorkspaceIdentity(view.Partition,view.Container,tree,binding.Sha256,cancel))!=binding.Identity)
                throw new InvalidDataException("The active workspace and the original APFS image do not match.");
            tree.Verify(true,cancel);
            return tree;
        }
    }

    internal static string DiskWorkspaceIdentity(NativeDiskLayout layout,Partition part,Container container,
        Catalog tree,string diskSha256,CancellationToken cancel)
    {
        if(!layout.CopyValid || part!=new Partition(layout.PartitionStart,layout.PartitionBytes,layout.PartitionId,
            "APFS",layout.SectorBytes) || part.Length!=container.Capacity || tree.Historical || tree.Snapshot!=null ||
            container.Latest.Xid!=tree.Volume.Xid || tree.NeedsAttention ||
            tree.SpaceReview is not {Complete:true,Consistent:true} || !tree.VolumeSpace.Consistent)
            throw new InvalidDataException("Expected the current volume in a verified single-partition disk image.");
        return HashWorkspaceView(part,container,container.Latest,tree,diskSha256,layout.DiskBytes,null,cancel,null);
    }

    internal void ConfirmExisting(Catalog bound,string digest)
    {
        lock(gate)
        {
            EnsureCanChange();
            if(!ReferenceEquals(Catalog,bound) || source is not ImageSource file || !file.SameFile ||
                ImageCheck is not {} proof || !digest.Equals(proof.StoredSha256,StringComparison.OrdinalIgnoreCase))
                throw new IOException("The original APFS session changed.");
        }
    }
}

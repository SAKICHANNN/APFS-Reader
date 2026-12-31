using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // The journal belongs to the entire original disk image. APFS offsets
    // still start at zero in the bounded slice used by the existing writer.
    internal sealed class DiskBinding
    {
        internal ExistingVolume Source {get;}
        internal NativeDiskLayout Layout {get;}
        internal string DiskSha256 {get;}
        internal string PartitionSha256 {get;}
        internal string Identity {get;}
        internal CopyLayout? Copy {get;}

        internal DiskBinding(ImageSource input,CancellationToken cancel,Action<long,long>? progress=null,
            bool planCopy=false)
        {
            cancel.ThrowIfCancellationRequested();
            WorkspaceFileGuard.CheckDiskPath(input.PathName);
            Need(input.SameFile,"disk image changed before inspection");
            var (layout,part,envelope)=GptEnvelope.Inspect(input);
            Layout=layout;
            Source=new ExistingVolume(new Pages(part.Open(input)),false,cancel);
            Need(Source.ContainerId!=Source.Volume.Uuid && Source.ContainerId!=Guid.Empty &&
                Source.Volume.Uuid!=Guid.Empty && Source.ContainerId!=layout.DiskId &&
                Source.ContainerId!=layout.PartitionId && Source.Volume.Uuid!=layout.DiskId &&
                Source.Volume.Uuid!=layout.PartitionId,"ambiguous disk and APFS identities");
            var box=new Container(Source.image,cancel);
            Need(box.Latest.Xid==Source.Checkpoint.Xid && box.Latest.Block==Source.Checkpoint.Block,
                "disk image checkpoint");
            Source.View.Verify(true,cancel);

            // Header, table and alignment bytes match the canonical layout.
            // Recheck them after hashing the entire APFS partition.
            (DiskSha256,PartitionSha256,Copy)=Source.DiskDigests(envelope,cancel,progress,planCopy);
            envelope.Verify(input);
            Identity=Session.DiskWorkspaceIdentity(layout,part,box,Source.View,DiskSha256,cancel);
            Need(input.SameFile,"disk image changed during inspection");
        }
    }

    internal (string Disk,string Partition,CopyLayout? Copy) DiskDigests(GptEnvelope envelope,
        CancellationToken cancel,Action<long,long>? progress,bool planCopy=false)
    {
        var layout=envelope.Layout;
        cancel.ThrowIfCancellationRequested();
        Need(layout.PartitionBytes==Length,"partition length changed");
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        progress?.Invoke(0,layout.DiskBytes);
        hash.AppendData(envelope.Leading);
        void Report(long at,long total)=>progress?.Invoke(layout.PartitionStart+at,layout.DiskBytes);
        var copy=planCopy && NativeDiskLayout.SparseCopy(Length)?new CopyLayout(this,cancel,Report,hash):null;
        string partition=copy?.Digest??image.Hash(cancel,Report,(_,data)=>hash.AppendData(data));
        hash.AppendData(envelope.Trailing);
        progress?.Invoke(layout.DiskBytes,layout.DiskBytes);
        cancel.ThrowIfCancellationRequested();
        return (Convert.ToHexString(hash.GetHashAndReset()),partition,copy);
    }

    internal sealed partial class Editor
    {
        internal static ExistingVolume BorrowReplay(DiskBinding binding,WorkspaceLog log,
            WorkspaceReceipt receipt,CancellationToken cancel)=>
            Replay(binding.Source,binding.Identity,log,receipt,cancel,true);
    }
}

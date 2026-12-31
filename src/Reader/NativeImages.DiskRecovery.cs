using Apfs.Core;
using System.Security.Cryptography;
using System.Text;

namespace Apfs.Reader;

/// <summary>
/// A read-only review of edits from a disk journal without a retained
/// disconnect check. The proposed digest covers the entire APFS partition.
/// Each published copy gets two new GPT IDs and its own whole-file hash.
/// </summary>
public sealed record NativeDiskRevisionReview(string Label,long ImageBytes,long MinimumFreeBytes,
    int SectorBytes,long PartitionBytes,Guid ContainerId,Guid VolumeId,ulong OriginalCheckpoint,
    ulong PlannedCheckpoint,long Generation,long WorkspaceBytes,int Files,int Folders,long DataBytes,
    string SourceSha256,string SourcePartitionSha256,string WorkspaceSha256,string PlannedPartitionSha256,
    string ReviewId)
{
    public bool FreshnessUnknown=>true;
}

public static partial class NativeImages
{
    sealed record DiskDraft(Draft Partition,NativeDiskLayout Plan,string SourceHash,string PlannedHash)
    {
        // Bind both originals and the complete APFS result. The source
        // already commits to the exact sector size and partition geometry.
        // Never reuse a preview's GPT identifiers in a second publication.
        internal string ReviewId=>Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(
            $"APFS Reader disk recovery v1\n{SourceHash}\n{Partition.Receipt.Sha256}\n{Partition.PlannedHash}\n")));
    }

    /// <summary>Inspect a committed journal without creating any output.
    /// With a retained check, always use SaveDiskRevision instead.</summary>
    public static NativeDiskRevisionReview ReviewDiskRevision(string image,string workspace,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        ReadDiskRevision<NativeDiskRevisionReview>(image,workspace,null,cancel,progress,disk=>
        {
            var draft=disk.Partition;
            var next=draft.Next;
            next.View.Verify(true,cancel);
            var totals=RevisionTotals(next.View,cancel);
            long minimum=checked((draft.Layout?.RequiredBytes??next.Length)+
                2L*NativeDiskLayout.Padding+FreshImageFile.ReserveBytes);
            draft.Recheck();
            return new(next.Volume.Name,disk.Plan.DiskBytes,minimum,disk.Plan.SectorBytes,next.Length,
                next.ContainerId,next.Volume.Uuid,draft.OriginalCheckpoint,next.Checkpoint.Xid,
                draft.Receipt.Generation,draft.Receipt.Bytes,totals.Files,totals.Folders,totals.Bytes,
                disk.SourceHash,draft.OriginalHash,draft.Receipt.Sha256,draft.PlannedHash,disk.ReviewId);
        });

    /// <summary>Create a separate private GPT disk with the reviewed APFS
    /// bytes. The review cannot establish whether the journal is current.</summary>
    public static DiskRevisionResult RecoverDiskRevision(string image,string workspace,string destination,
        string reviewId,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        ValidateDiskTarget(image,destination);
        string observed=ImageWorkspaceOpen.NormalizeDigest(reviewId);
        return ReadDiskRevision(image,workspace,null,cancel,progress,disk=>
        {
            if(observed!=disk.ReviewId)
                throw new InvalidDataException("The disk or edits differ from the preview. Review both files again.");
            return WriteDiskRevision(disk,destination,cancel,progress);
        });
    }
}

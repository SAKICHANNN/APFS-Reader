using System.Security.Cryptography;
using System.Text;
using Apfs.Core;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

/// <summary>
/// A proposed recovery from a committed log with no independent disconnect
/// check. Neither the inputs nor their freshness are vouched for by this ID.
/// File totals describe the proposed volume and include linked names.
/// </summary>
public sealed record NativeRevisionReview(string Label,long ImageBytes,long MinimumFreeBytes,
    Guid ContainerId,Guid VolumeId,ulong OriginalCheckpoint,ulong PlannedCheckpoint,
    long Generation,long WorkspaceBytes,int Files,int Folders,long DataBytes,
    string SourceSha256,string WorkspaceSha256,string PlannedSha256,string ReviewId)
{
    public bool FreshnessUnknown=>true;
}

public static partial class NativeImages
{
    // No object that borrows the source or journal can escape to the caller.
    sealed record Draft(ExistingVolume Next,ExistingVolume.CopyLayout? Layout,
        WorkspaceReceipt Receipt,string OriginalHash,string PlannedHash,ulong OriginalCheckpoint,Action Recheck)
    {
        // Separate this content pin from every individual file digest and
        // from the user-held .apfscheck. It is not a disconnect receipt.
        internal string ReviewId=>Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(
            $"APFS Reader recovery v1\n{OriginalHash}\n{Receipt.Sha256}\n{PlannedHash}\n")));
    }

    /// <summary>Inspect a closed journal after an interruption without writing
    /// any file. Always use SaveRevision with a retained check when available.</summary>
    public static NativeRevisionReview ReviewRevision(string image,string workspace,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        ReadRevision<NativeRevisionReview>(image,workspace,null,cancel,progress,draft=>
        {
            var next=draft.Next;
            next.View.Verify(true,cancel);
            var totals=RevisionTotals(next.View,cancel);
            long minimum=checked((draft.Layout?.RequiredBytes??next.Length)+FreshImageFile.ReserveBytes);
            draft.Recheck();
            return new(next.Volume.Name,next.Length,minimum,next.ContainerId,next.Volume.Uuid,
                draft.OriginalCheckpoint,next.Checkpoint.Xid,draft.Receipt.Generation,draft.Receipt.Bytes,
                totals.Files,totals.Folders,totals.Bytes,draft.OriginalHash,draft.Receipt.Sha256,
                draft.PlannedHash,draft.ReviewId);
        });

    /// <summary>Create a new review copy only if both inputs and the complete
    /// proposed image still match a prior ReviewRevision result. Freshness
    /// remains unknown. Never treat this result as a disconnect check.</summary>
    public static ImageResult RecoverRevision(string image,string workspace,string destination,
        string reviewId,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        ValidateRevisionTarget(image,destination);
        string observed=ImageWorkspaceOpen.NormalizeDigest(reviewId);
        return ReadRevision(image,workspace,null,cancel,progress,draft=>
        {
            if(observed!=draft.ReviewId)
                throw new InvalidDataException("This recovery differs from the one you reviewed. Review both files again.");
            return WriteRevision(draft,destination,cancel,progress);
        });
    }
}

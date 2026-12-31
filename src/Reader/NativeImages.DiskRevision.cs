using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

/// <summary>Bytes and Sha256 cover the entire disk image. PartitionSha256
/// covers only the APFS container inside it. Both source digests describe
/// the original disk that the saved workspace was created against.</summary>
public sealed record DiskRevisionResult(string Path,string Label,long Bytes,string Sha256,
    NativeDiskLayout Layout,Guid ContainerId,Guid VolumeId,int Files,int Folders,long DataBytes,long FreeBytes,
    string SourceSha256,string SourcePartitionSha256,string PartitionSha256,string WorkspaceSha256,long Generation);

public static partial class NativeImages
{
    /// <summary>
    /// Save a closed workspace from a supported single-partition GPT image
    /// into a new private disk image. Both GPT IDs change. The APFS IDs,
    /// prior checkpoints and unused bytes are retained. The copy can
    /// contain deleted data. Keep the original and copy separate.
    /// </summary>
    public static DiskRevisionResult SaveDiskRevision(string image,string workspace,string destination,
        string expectedWorkspace,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        ValidateDiskTarget(image,destination);
        string expected=ImageWorkspaceOpen.NormalizeDigest(expectedWorkspace);
        return ReadDiskRevision(image,workspace,expected,cancel,progress,
            disk=>WriteDiskRevision(disk,destination,cancel,progress));
    }

    static void ValidateDiskTarget(string image,string destination)
    {
        WorkspaceFileGuard.CheckDiskPath(image);
        WorkspaceFileGuard.CheckDiskPath(destination);
        if(image.Equals(destination,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a new file for the edited disk.");
    }

    static T ReadDiskRevision<T>(string image,string workspace,string? expected,
        CancellationToken cancel,IProgress<ScanProgress>? progress,Func<DiskDraft,T> use)
    {
        cancel.ThrowIfCancellationRequested();
        WorkspaceFileGuard.CheckDiskPath(image);
        WorkspaceFileGuard.CheckPath(workspace);
        Report(progress,cancel,"Checking the original GPT disk and saved edits");
        using var pin=WorkspaceFileGuard.Examine(workspace);
        using var input=new ImageSource(image,cancel);
        var binding=new ExistingVolume.DiskBinding(input,cancel,
            (at,total)=>Report(progress,cancel,"Checking original disk bytes",at,total));
        RequireLabel(binding.Source.Volume.Name);
        using var log=new WorkspaceLog(pin.Stream,binding.Identity,false,cancel);
        var receipt=WorkspaceReceipt.Capture(log,pin.Stream,binding.Identity,expected,cancel,progress);
        if(expected==null && receipt.Generation==0)
            throw new InvalidDataException("This journal has no committed edits to review.");
        pin.VerifyLocalHistory();
        Report(progress,cancel,"Applying the saved edits to the APFS partition");
        var next=ExistingVolume.Editor.BorrowReplay(binding,log,receipt,cancel);
        var plan=NewDiskLayout(binding.Layout,next);
        var (whole,partition,copy)=next.DiskDigests(new GptEnvelope(plan),cancel,
            (at,total)=>Report(progress,cancel,"Checking planned disk bytes",at,total),planCopy:true);
        if(!input.SameFile)throw new IOException("The original disk image changed during replay.");
        void Recheck()=>RecheckOriginals(pin,input,log,receipt,binding.DiskSha256,cancel,progress);
        var draft=new Draft(next,copy,receipt,binding.PartitionSha256,partition,binding.Source.Checkpoint.Xid,Recheck);
        cancel.ThrowIfCancellationRequested();
        return use(new(draft,plan,binding.DiskSha256,whole));
    }

    static DiskRevisionResult WriteDiskRevision(DiskDraft disk,string destination,CancellationToken cancel,
        IProgress<ScanProgress>? progress)
    {
        var (draft,plan,source,whole)=disk;
        var copy=draft.Layout;
        cancel.ThrowIfCancellationRequested();
        using var stage=copy==null?FreshImageFile.CreatePartition(destination,plan):
            FreshImageFile.CreateDiskCopy(destination,plan,copy);
        return PublishRevision<DiskRevisionResult>(draft,destination,stage,cancel,progress,result=>
        {
            Report(progress,cancel,"Checking the complete GPT image");
            if(stage.FinalDiskDigest(cancel)!=whole)
                throw new InvalidDataException("The complete disk differs from the planned revision.");
            return new(destination,result.Label,plan.DiskBytes,whole,plan,result.ContainerId,result.VolumeId,
                result.Files,result.Folders,result.DataBytes,result.FreeBytes,source,
                draft.OriginalHash,draft.PlannedHash,draft.Receipt.Sha256,draft.Receipt.Generation);
        });
    }

    static NativeDiskLayout NewDiskLayout(NativeDiskLayout original,ExistingVolume volume)
    {
        var plan=NativeDiskLayout.New(original.SectorBytes,original.PartitionBytes);
        Guid[] ids=[original.DiskId,original.PartitionId,volume.ContainerId,volume.Volume.Uuid,plan.DiskId,plan.PartitionId];
        if(ids.Distinct().Count()!=ids.Length || volume.Length!=plan.PartitionBytes)
            throw new InvalidDataException("The new disk must have two distinct new GPT identifiers.");
        return plan;
    }
}

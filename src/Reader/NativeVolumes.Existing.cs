using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

public static partial class NativeVolumes
{
    static bool CompleteHash(string? text)=>Digest(text) && text==text!.ToUpperInvariant() && text.Any(c=>c!='0');

    static void ValidateExisting(DriveRequest r,string[] images)
    {
        if(r.NativeExistingBytes is not long bytes || !ExistingVolume.FlatSize(bytes) ||
            r.NativeTarget is not {} target || !CompleteHash(r.NativeBaseSha256) ||
            r.Previous!=null || r.HistoryBytes!=null || r.NativeDisk!=null ||
            !r.CreateWorkspace || !r.CheckSpace || r.AllowPartial || r.ResourceStreams ||
            r.Device!=null || r.Demo || r.Snapshot!=null || r.PartitionIndex!=null ||
            r.ExpectedWorkspace!=null || r.ExpectedIndex!=null || r.LocalDrive ||
            r.PreviewWithCheck!=null || r.PreviewGeneration!=null ||
            r.Letter==null || r.Partition!=1 || r.Checkpoint is not (>0 and <int.MaxValue) ||
            r.ExpectedVolumeXid!=r.Checkpoint || r.Volume==null || r.ExpectedContainer==null ||
            r.Volume==Guid.Empty || r.ExpectedContainer==Guid.Empty || r.Volume==r.ExpectedContainer ||
            images.Length!=1 || images[0]!=r.Images[0] || r.Workspace!=WorkspacePath(target))
            throw new ArgumentException("The new copy must match the selected source, volume and checkpoint.");
        Separate(images[0],target);
        WorkspaceFileGuard.CheckPath(r.Workspace);
    }

    static bool ExistingReady(DriveRequest r,DriveStatus s)=>
        r.NativeBaseSha256==s.NativeExistingSha256 && r.NativeExistingBytes==s.Capacity &&
        r.Images is [string path] && Path.GetFileName(path)==s.SourceName &&
        r.ExpectedContainer==s.ContainerId && r.Volume==s.VolumeId && r.Checkpoint==s.VolumeXid &&
        s.NativeXid==(int)s.VolumeXid && s.NativeGeneration==0 &&
        s.WorkspaceGeneration==0 && s.WorkspaceBytes==4096;

    static bool ExistingLineage(DriveStatus s,bool detached)
    {
        if(!CompleteHash(s.NativeExistingSha256) || s.NativeDisk!=null || s.NativePreviousSha256!=null ||
            s.LocalDrive || s.LocalPreviewGeneration!=null || s.PublishedWorkspace ||
            s.NativeHistoryStartXid!=null || s.NativeHistoryKey!=null ||
            s.ContainerId==Guid.Empty || s.VolumeId==Guid.Empty || s.ContainerId==s.VolumeId ||
            s.ContainerId!=s.NativeContainerId || s.VolumeId!=s.NativeVolumeId ||
            s.NativeCapacityBytes!=s.Capacity || !ExistingVolume.FlatSize(s.Capacity) ||
            s.NativeFreeBytes%4096!=0 || s.NativeFreeBytes>(128L<<20) || s.VolumeXid is 0 or >=int.MaxValue || s.Checkpoint!=s.VolumeXid ||
            s.NativeXid<(int)s.VolumeXid || (long)s.NativeXid!.Value-(long)s.VolumeXid>s.NativeGeneration ||
            s.SourceName is not {Length:>5} name || !name.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(name)!=name || name.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
            WindowsNames.HasDisplayControl(name) || WindowsNames.HasDisplayControl(s.NativeTargetName!) ||
            WindowsNames.HasDisplayControl(s.VolumeName))
            return false;
        // An accepted journal generation may cancel an earlier change before
        // the next APFS flush. Only a new APFS transaction changes the image.
        return !detached || CompleteHash(s.WorkspaceSha256) && CompleteHash(s.NativeSha256) &&
            s.WorkspaceSha256!=s.NativeExistingSha256 && s.WorkspaceSha256!=s.NativeSha256 &&
            (s.NativeXid==(int)s.VolumeXid)==(s.NativeSha256==s.NativeExistingSha256);
    }

    internal static void PreviewExisting(string target,long bytes)
    {
        if(!ExistingVolume.FlatSize(bytes))throw new InvalidDataException("Unsupported APFS image size.");
        // Full copy, first journal payload, record framing, manifest and seals.
        // Both previews charge the same additional reserve on the same parent.
        long payload=Math.Min(bytes,128L<<20);
        long required=checked(bytes+payload+(payload/WorkspaceData.Page+1)*4096+(18L<<20)+4096);
        string workspace=WorkspacePath(target);
        WorkspaceFileGuard.CheckPath(workspace);
        WorkspaceFileGuard.PreviewImage(target,required);
        WorkspaceFileGuard.PreviewWorkspace(workspace,required);
    }

    // Preparation ends before WinFsp sees this drive. The caller owns the
    // three leases on success. A failure never renames a staging file.
    internal static (WorkspaceFileGuard Pin,WorkspaceLog Log,WorkspaceTree Tree,ExistingActiveImage Image)
        PrepareExisting(DriveRequest request,Session session,CancellationToken cancel,
            IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        var r=request.Validate(true);
        if(r.NativeExistingBytes is not long bytes || session.Failed || session.Device!=null ||
            session.Active is not {} view || session.Catalog is not {} catalog || catalog.NeedsAttention ||
            session.Layout.Count!=1 || session.Location!=r.Images.Single() || session.ImageFileBytes!=bytes ||
            catalog.Capacity!=bytes || catalog.Volume.Uuid!=r.Volume || catalog.Volume.Xid!=r.Checkpoint ||
            view.Container.Uuid!=r.ExpectedContainer || view.Selection.Checkpoint.Xid!=r.Checkpoint ||
            view.Selection.Volumes.Count!=1 || view.Selection.Historical || catalog.Snapshot!=null)
            throw new InvalidDataException("The selected flat APFS volume changed.");
        NativeImages.RequireLabel(catalog.Volume.Name);
        string identity=session.WorkspaceIdentity(cancel,progress);
        if(session.ImageCheck is not {} verified || verified.StoredBytes!=bytes ||
            !verified.StoredSha256.Equals(r.NativeBaseSha256,StringComparison.OrdinalIgnoreCase))
            throw new IOException("The source image no longer matches the checked copy.");
        PreviewExisting(r.NativeTarget!,bytes);
        cancel.ThrowIfCancellationRequested();
        var pin=WorkspaceFileGuard.Open(r.Workspace!,true);
        try
        {
            var log=new WorkspaceLog(pin.Stream,identity,true,cancel);
            try
            {
                var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes,cancel,imageAttributes:true);
                if(tree.FreeBytes==0)throw new IOException("Not enough room for the editable copy.");
                var image=new ExistingActiveImage(r.NativeTarget!,session,tree,pin,cancel);
                return (pin,log,tree,image);
            }
            catch{log.Dispose();throw;}
        }
        catch{pin.Dispose();throw;}
    }

    internal static DriveRequest ExistingRequest(string image,string target,char letter,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        letter=DriveLetters.Normalize(letter);
        Separate(image,target);
        using var input=new ImageSource(image,cancel);
        var source=ExistingVolume.BorrowFlat(input,cancel);
        NativeImages.RequireLabel(source.Volume.Name);
        var proof=new ExistingVolume.SourceBinding(source,cancel);
        if(!input.SameFile)throw new IOException("The source image changed during the check.");
        var request=new DriveRequest
        {
            Images=[input.PathName],NativeBaseSha256=proof.Sha256,NativeExistingBytes=input.Length,
            Volume=source.Volume.Uuid,ExpectedContainer=source.ContainerId,Partition=1,Letter=letter,
            Checkpoint=source.Checkpoint.Xid,ExpectedVolumeXid=source.Volume.Xid,
            Workspace=WorkspacePath(target),NativeTarget=target,CreateWorkspace=true,CheckSpace=true
        }.Validate(false);
        PreviewExisting(target,input.Length);
        cancel.ThrowIfCancellationRequested();
        return request;
    }
}

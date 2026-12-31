using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

public static partial class NativeVolumes
{
    static bool CompleteHash(string? text)=>Digest(text) && text==text!.ToUpperInvariant() && text.Any(c=>c!='0');

    internal static bool FreshDiskPair(NativeDiskLayout? source,NativeDiskLayout? target,long bytes,
        Guid? container,Guid? volume)=>
        source is {Valid:true} && target is {Valid:true} && source.PartitionBytes==bytes &&
        target.PartitionBytes==bytes && source.SectorBytes==target.SectorBytes &&
        Separate(source,container,volume) && Separate(target,container,volume) &&
        Separate(target,source.DiskId,source.PartitionId);

    static bool CopyGeometry(ReopenDisk? source,NativeDiskLayout? target,long bytes,
        Guid? container,Guid? volume,string? whole)=>source==null?target==null:
        FreshDiskPair(source.Layout,target,bytes,container,volume) && CompleteHash(source.PartitionSha256) &&
        source.PartitionSha256!=whole;

    static void ValidateExisting(DriveRequest r,string[] images)
    {
        if(r.NativeExistingBytes is not long bytes || !ExistingVolume.RevisionSize(bytes) ||
            r.NativeTarget is not {} target || !CompleteHash(r.NativeBaseSha256) ||
            r.Previous!=null || r.HistoryBytes!=null ||
            !CopyGeometry(r.NativeExistingDisk,r.NativeDisk,bytes,r.ExpectedContainer,r.Volume,r.NativeBaseSha256) ||
            !r.CreateWorkspace || !r.CheckSpace || r.AllowPartial || r.ResourceStreams ||
            r.Device!=null || r.Demo || r.Snapshot!=null || r.PartitionIndex!=null ||
            r.ExpectedWorkspace!=null || r.ExpectedIndex!=null || r.LocalDrive ||
            r.PreviewWithCheck!=null || r.PreviewGeneration!=null ||
            r.Letter==null || r.Partition!=1 || r.Checkpoint is not (>0 and <int.MaxValue) ||
            r.ExpectedVolumeXid!=r.Checkpoint || r.Volume==null || r.ExpectedContainer==null ||
            r.Volume==Guid.Empty || r.ExpectedContainer==Guid.Empty || r.Volume==r.ExpectedContainer ||
            images.Length!=1 || images[0]!=r.Images[0] || r.Workspace!=WorkspacePath(target))
            throw new ArgumentException("The new copy must match the selected source, volume and checkpoint.");
        Separate(images[0],target,r.NativeDisk!=null);
        WorkspaceFileGuard.CheckPath(r.Workspace);
    }

    static bool ExistingReady(DriveRequest r,DriveStatus s)=>
        r.NativeBaseSha256==s.NativeExistingSha256 && r.NativeExistingBytes==s.Capacity &&
        r.NativeExistingDisk==s.NativeExistingDisk &&
        r.Images is [string path] && Path.GetFileName(path)==s.SourceName &&
        r.ExpectedContainer==s.ContainerId && r.Volume==s.VolumeId && r.Checkpoint==s.VolumeXid &&
        s.NativeXid==(int)s.VolumeXid && s.NativeGeneration==0 &&
        s.WorkspaceGeneration==0 && s.WorkspaceBytes==4096;

    static bool ExistingLineage(DriveStatus s,bool detached)
    {
        var input=s.NativeExistingDisk;
        string suffix=input==null?".apfs":".img";
        if(!CompleteHash(s.NativeExistingSha256) || s.NativePreviousSha256!=null ||
            !CopyGeometry(input,s.NativeDisk,s.Capacity,s.ContainerId,s.VolumeId,s.NativeExistingSha256) ||
            s.LocalDrive || s.LocalPreviewGeneration!=null || s.PublishedWorkspace ||
            s.NativeHistoryStartXid!=null || s.NativeHistoryKey!=null ||
            s.ContainerId==Guid.Empty || s.VolumeId==Guid.Empty || s.ContainerId==s.VolumeId ||
            s.ContainerId!=s.NativeContainerId || s.VolumeId!=s.NativeVolumeId ||
            s.NativeCapacityBytes!=s.Capacity || !ExistingVolume.RevisionSize(s.Capacity) ||
            s.NativeFreeBytes%4096!=0 || s.NativeFreeBytes>ExistingVolume.JournalLimit(s.Capacity) || s.VolumeXid is 0 or >=int.MaxValue || s.Checkpoint!=s.VolumeXid ||
            s.NativeXid<(int)s.VolumeXid || (long)s.NativeXid!.Value-(long)s.VolumeXid>s.NativeGeneration ||
            s.SourceName is not {} name || name.Length<=suffix.Length ||
            !name.EndsWith(suffix,StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(name)!=name || name.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
            WindowsNames.HasDisplayControl(name) || WindowsNames.HasDisplayControl(s.NativeTargetName!) ||
            WindowsNames.HasDisplayControl(s.VolumeName))
            return false;
        // An accepted journal generation may cancel an earlier change before
        // the next APFS flush. Only a new APFS transaction changes the image.
        if(!detached)return true;
        if(input!=null && (s.NativeDiskSha256==s.NativeExistingSha256 ||
            s.NativeDiskSha256==input.PartitionSha256 || s.WorkspaceSha256==input.PartitionSha256 ||
            s.NativeSha256==s.NativeExistingSha256))return false;
        // With no APFS edits, the partition is unchanged. The new GPT IDs
        // still require a different digest for the complete disk image.
        return CompleteHash(s.WorkspaceSha256) && CompleteHash(s.NativeSha256) &&
            s.WorkspaceSha256!=s.NativeExistingSha256 && s.WorkspaceSha256!=s.NativeSha256 &&
            (s.NativeXid==(int)s.VolumeXid)==(s.NativeSha256==(input?.PartitionSha256??s.NativeExistingSha256));
    }

    // The seed comes from the full source scan, never from the manager's
    // request. Leave room for a sequential edit plus two band edges. The
    // publication guard still charges every actual band for scattered writes.
    static bool SparseCopy(long bytes,bool disk)=>disk?ChunkActiveImage.Supports(bytes):!ExistingVolume.FlatSize(bytes);

    internal static (long Minimum,long Growth) CopyBudget(long bytes,long seed,bool disk=false)
    {
        const int unit=ExistingVolume.CopyLayout.Unit;
        long edges=disk?2L*NativeDiskLayout.Padding:0;
        if(!ExistingVolume.RevisionSize(bytes) || disk && !NativeDiskLayout.Supported(bytes) || seed<=edges)
            throw new InvalidDataException("Unsupported APFS image size or allocation.");
        // A single byte in a short final band reserves the same space as
        // a full band. Use the same upper bound for empty bands and growth.
        bool dense=!SparseCopy(bytes,disk);
        long ceiling=edges+(dense?bytes:ExistingVolume.CopyLayout.ChargeCeiling(bytes));
        if(seed>ceiling || (dense?seed!=ceiling:(seed-edges)%unit!=0))
            throw new InvalidDataException("Unexpected initial copy allocation.");
        long payload=Math.Min(bytes,ExistingVolume.JournalLimit(bytes));
        long growth=Math.Min(ceiling-seed,payload+2*unit);
        long journal=checked(4096+payload+(payload/WorkspaceData.Page+1)*4096);
        return (checked(seed+growth+journal+WorkspaceTree.SnapshotReserve(false)),growth);
    }

    static (long Minimum,long Growth) PreviewExisting(string target,long bytes,long seed,bool disk)
    {
        var budget=CopyBudget(bytes,seed,disk);
        WorkspaceFileGuard.PreviewCopyPair(target,budget.Minimum-FreshImageFile.ReserveBytes,SparseCopy(bytes,disk),disk);
        return budget;
    }

    // Preparation ends before WinFsp sees this drive. The caller owns the
    // three leases on success. A failure never renames a staging file.
    internal static (WorkspaceFileGuard Pin,WorkspaceLog Log,WorkspaceTree Tree,ExistingActiveImage Image)
        PrepareExisting(DriveRequest request,Session session,CancellationToken cancel,
            PreparationMeter? meter=null)
    {
        cancel.ThrowIfCancellationRequested();
        var r=request.Validate(true);
        if(r.NativeExistingBytes is not long bytes || session.Failed || session.Device!=null ||
            session.Active is not {} view || session.Catalog is not {} catalog || catalog.NeedsAttention ||
            session.Layout.Count!=1 || session.Location!=r.Images.Single() ||
            session.ImageFileBytes!=(r.NativeExistingDisk?.Layout.DiskBytes??bytes) ||
            catalog.Capacity!=bytes || catalog.Volume.Uuid!=r.Volume || catalog.Volume.Xid!=r.Checkpoint ||
            view.Container.Uuid!=r.ExpectedContainer || view.Selection.Checkpoint.Xid!=r.Checkpoint ||
            view.Selection.Volumes.Count!=1 || view.Selection.Historical || catalog.Snapshot!=null)
            throw new InvalidDataException("The selected APFS volume changed.");
        NativeImages.RequireLabel(catalog.Volume.Name);
        string identity=session.WorkspaceIdentity(cancel,meter?.Source(false));
        if(session.ImageCheck is not {} verified || verified.StoredBytes!=session.ImageFileBytes ||
            !verified.StoredSha256.Equals(r.NativeBaseSha256,StringComparison.OrdinalIgnoreCase))
            throw new IOException("The source image no longer matches the checked copy.");
        using var source=new FreshImageFile.CopySource(session.Location,r.NativeTarget!,cancel,session,meter,r.NativeDisk);
        if(source.Binding.DiskReference!=r.NativeExistingDisk || source.DestinationDisk!=r.NativeDisk)
            throw new InvalidDataException("The disk layout or partition digest differs from the request.");
        if(source.Binding.Identity!=identity || source.Binding.Source.Length!=bytes ||
            !source.Binding.StoredSha256.Equals(r.NativeBaseSha256,StringComparison.OrdinalIgnoreCase))
            throw new IOException("The two checks of the original image disagree.");
        long growth=PreviewExisting(r.NativeTarget!,bytes,source.SeedBytes,r.NativeDisk!=null).Growth;
        cancel.ThrowIfCancellationRequested();
        var pin=WorkspaceFileGuard.Open(r.Workspace!,true);
        try
        {
            var log=new WorkspaceLog(pin.Stream,identity,true,cancel);
            try
            {
                long JournalRoom()=>Math.Max(0,pin.AvailableBytes()-growth);
                var tree=new WorkspaceTree(catalog,log,JournalRoom,cancel,imageAttributes:true);
                if(tree.FreeBytes==0)throw new IOException("Not enough room for the editable copy.");
                var image=new ExistingActiveImage(r.NativeTarget!,session,tree,pin,cancel,meter,source);
                return (pin,log,tree,image);
            }
            catch{log.Dispose();throw;}
        }
        catch{pin.Dispose();throw;}
    }

    /// <summary>
    /// Check a regular APFS file and two vacant destination names. Does not
    /// create files, choose a letter, start a worker or reserve disk space.
    /// A supplied SHA-256 must cover the complete original file.
    /// </summary>
    public static NativeCopyPlan PreviewCopy(string image,string target,string? expectedSha256=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        PlanCopy(image,target,false,expectedSha256,cancel,progress);

    internal static NativeCopyPlan PlanCopy(string image,string target,bool disk,string? expectedSha256=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        if(expectedSha256!=null && (!Digest(expectedSha256) || expectedSha256.All(c=>c=='0')))
            throw new ArgumentException("Use the full SHA-256 of the original APFS file.",nameof(expectedSha256));
        Separate(image,target,disk);
        using var input=new ImageSource(image,cancel);
        void Track(long at,long total)=>progress?.Report(new("Checking original image bytes",at,total));
        var proof=disk?new ExistingVolume.SourceBinding(input,null,cancel,Track):
            new ExistingVolume.SourceBinding(ExistingVolume.BorrowFlat(input,cancel),cancel,Track,planCopy:true);
        var source=proof.Source;
        NativeImages.RequireLabel(source.Volume.Name);
        if(source.Volume.Xid>=int.MaxValue || source.ContainerId==Guid.Empty ||
            source.Volume.Uuid==Guid.Empty || source.ContainerId==source.Volume.Uuid ||
            source.View.NeedsAttention || source.View.Stats.PathsToReview!=0)
            throw new NotSupportedException("This APFS volume cannot be edited safely.");
        _=WorkspaceTree.SourceNodes(source.View,true,cancel);
        if(!input.SameFile)throw new IOException("The source image changed during the check.");
        if(expectedSha256!=null && !proof.StoredSha256.Equals(expectedSha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The original APFS file differs from the saved SHA-256.");
        long minimum=PreviewExisting(target,source.Length,proof.SeedBytes,disk).Minimum;
        cancel.ThrowIfCancellationRequested();
        return new(input.PathName,target,proof,minimum);
    }

    /// <summary>
    /// Start an editable drive for this checked copy. The original stays
    /// read-only. Safely detach to publish the new file. The two files share
    /// APFS identities and may contain deleted data. Keep them separate.
    /// </summary>
    public static async Task<DriveStatus> StartCopyAsync(NativeCopyPlan plan,char letter,
        CancellationToken cancel=default,IProgress<string>? progress=null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancel.ThrowIfCancellationRequested();
        var request=plan.Request(letter);
        _=DrivePipe.Control(request.Letter!.Value);
        progress?.Report(MountRuntime.EnglishLabels?"Checking the new copy and journal names…":"正在核对副本和工作区文件名…");
        await Task.Run(()=>PreviewExisting(plan.Destination,plan.PartitionBytes,plan.SeedBytes,
            plan.SourceDisk!=null),cancel).ConfigureAwait(false);
        return await DriveController.StartAsync(request,cancel,progress).ConfigureAwait(false);
    }
}

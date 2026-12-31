using Apfs.Reader.Transactions;

namespace Apfs.Reader;

/// <summary>
/// One inspected image and its proposed destination. The worker
/// rechecks the source and destination before accepting any edits.
/// </summary>
public sealed class NativeCopyPlan
{
    public string Image {get;}
    public string Destination {get;}
    public string Workspace=>NativeVolumes.WorkspacePath(Destination);
    /// <summary>All original bytes, including the partition table of a disk image.</summary>
    public string SourceSha256 {get;}
    public long ImageBytes {get;}
    internal ReopenDisk? DiskReference {get;}
    public NativeDiskLayout? SourceDisk=>DiskReference?.Layout;
    public string? SourcePartitionSha256=>DiskReference?.PartitionSha256;
    public long PartitionBytes=>SourceDisk?.PartitionBytes??ImageBytes;
    /// <summary>Space budget for the initial copy. Charging a partial final
    /// band in full can put this value above the logical image length.</summary>
    public long SeedBytes {get;}
    /// <summary>Requires an uncompressed, unencrypted NTFS destination folder.</summary>
    public bool UsesSparseStorage {get;}
    public string VolumeName {get;}
    public Guid ContainerId {get;}
    public Guid VolumeId {get;}
    public ulong Checkpoint {get;}
    /// <summary>Estimated initial file data budget. Directory entries, later
    /// checkpoints and local journal growth may reduce this amount.</summary>
    public long EditBytes {get;}
    /// <summary>Required free bytes at preparation, including local headroom.</summary>
    public long MinimumFreeBytes {get;}

    internal NativeCopyPlan(string image,string destination,ExistingVolume.SourceBinding binding,long minimum)
    {
        var source=binding.Source;
        Image=image;
        Destination=destination;
        SourceSha256=binding.StoredSha256;
        ImageBytes=binding.StoredBytes;
        DiskReference=binding.DiskReference;
        SeedBytes=binding.SeedBytes;
        UsesSparseStorage=binding.Layout!=null;
        VolumeName=source.Volume.Name;
        ContainerId=source.ContainerId;
        VolumeId=source.Volume.Uuid;
        Checkpoint=source.Checkpoint.Xid;
        EditBytes=source.EditBudget();
        MinimumFreeBytes=minimum;
    }

    internal DriveRequest Request(char letter)=>new DriveRequest
    {
        Images=[Image],NativeBaseSha256=SourceSha256,NativeExistingBytes=PartitionBytes,
        NativeExistingDisk=DiskReference,
        NativeDisk=SourceDisk is {} disk?NativeDiskLayout.New(disk.SectorBytes,disk.PartitionBytes):null,
        Volume=VolumeId,ExpectedContainer=ContainerId,Partition=1,Letter=letter,
        Checkpoint=Checkpoint,ExpectedVolumeXid=Checkpoint,
        Workspace=Workspace,NativeTarget=Destination,CreateWorkspace=true,CheckSpace=true
    }.Validate(false);
}

using Apfs.Core;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

public static partial class NativeVolumes
{
    /// <summary>APFS partition capacities in MiB. The outer test disk
    /// contains one new partition plus immutable GPT and alignment space.</summary>
    public static IReadOnlyList<int> DiskSizesMiB {get;}=Array.AsReadOnly<int>([4,16,64,128,192,512,1024,4096,16384,65536]);

    public static long MinimumDiskFreeBytes(int mib)
    {
        if(!DiskSizesMiB.Contains(mib) || !NativeDiskLayout.Supported((long)mib<<20))
            throw new ArgumentException("请选择支持的磁盘镜像容量。");
        return checked(MinimumFreeBytes(mib)+2L*NativeDiskLayout.Padding);
    }

    /// <summary>Verify local disk file name syntax without opening it.</summary>
    public static void CheckDiskPath(string path)=>WorkspaceFileGuard.CheckDiskPath(path);

    public static void PreviewDisk(string path,int mib,int sectorBytes=512)=>
        PreviewDisk(path,NativeDiskLayout.New(sectorBytes,(long)mib<<20));

    static void PreviewDisk(string path,NativeDiskLayout layout)
    {
        layout.Check();
        int mib=checked((int)(layout.PartitionBytes>>20));
        long required=MinimumDiskFreeBytes(mib)-FreshImageFile.ReserveBytes;
        string seed=BasePath(path),log=WorkspacePath(path);
        WorkspaceFileGuard.CheckDiskPath(path);
        WorkspaceFileGuard.CheckImagePath(seed);
        WorkspaceFileGuard.CheckPath(log);
        WorkspaceFileGuard.PreviewDisk(path,layout,required);
        WorkspaceFileGuard.PreviewImage(seed,required);
        WorkspaceFileGuard.PreviewWorkspace(log,required);
    }

    /// <summary>Create a writable Windows drive backed by an exclusive
    /// new .img file on local NTFS. No existing file or device is a target.</summary>
    public static Task<DriveStatus> StartDiskAsync(string path,int sizeMiB,string label,char letter,
        int sectorBytes=512,CancellationToken cancel=default,IProgress<string>? progress=null)=>
        StartCoreAsync(path,sizeMiB,label,letter,null,cancel,progress,
            NativeDiskLayout.New(sectorBytes,(long)sizeMiB<<20));

    static bool Separate(NativeDiskLayout disk,Guid? container,Guid? volume)=>
        container is {} c && volume is {} v && c!=Guid.Empty && v!=Guid.Empty && c!=v &&
        disk.DiskId!=c && disk.DiskId!=v && disk.PartitionId!=c && disk.PartitionId!=v;

    /// <summary>Supply the independently retained whole-file digest from
    /// the previous successful detach. The APFS digest cannot substitute.</summary>
    public static NativeResumePlan InspectPreviousDisk(string image,string expected,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        if(!Digest(expected) || expected.All(c=>c=='0'))
            throw new ArgumentException("请提供上次保存的整盘 SHA-256。");
        return ReopenSource.InspectDisk(image,expected.ToUpperInvariant(),cancel);
    }

    static bool DistinctDisks(ReopenReceipt? p,NativeDiskLayout next)=>
        p is {Disk:{} d} && d.Matches(p) && next.Valid &&
        d.Layout.SectorBytes==next.SectorBytes && p.Bytes==next.PartitionBytes &&
        Separate(next,d.Layout.DiskId,d.Layout.PartitionId) && Separate(next,p.ContainerId,p.VolumeId);

    static bool ImportedDisk(ReopenReceipt p,DriveStatus status)
    {
        if(p.Disk==null)return status.NativeDisk==null;
        return status.NativeDisk is {} next && DistinctDisks(p,next) &&
            Separate(p.Disk.Layout,status.ContainerId,status.VolumeId) &&
            Separate(p.Disk.Layout,status.NativeContainerId,status.NativeVolumeId);
    }

    static void ValidateDiskRequest(DriveRequest request,NativeDiskLayout disk)
    {
        disk.Check();
        if(request.NativeTarget is not {} path || request.HistoryBytes!=null ||
            request.Previous is {} prior && (prior.PreserveHistory || !DistinctDisks(prior.Expected,disk) ||
                !Separate(prior.Expected.Disk!.Layout,request.ExpectedContainer,request.Volume) ||
                string.Equals(prior.Expected.Disk.PartitionSha256,request.NativeBaseSha256,StringComparison.OrdinalIgnoreCase)) ||
            request.PartitionIndex!=null || request.ExpectedIndex!=null || request.ExpectedWorkspace!=null ||
            !Separate(disk,request.ExpectedContainer,request.Volume))
            throw new ArgumentException("请将新的分区保存到独立的磁盘镜像文件。");
        WorkspaceFileGuard.CheckDiskPath(path);
    }

    static bool DiskStatus(DriveStatus s,string name,bool detached)
    {
        if(s.NativeDisk is not {} disk)
            return s.NativeDiskSha256==null && name.Length>5 && name.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase);
        if(!(s.NativeExistingSha256==null?disk.Valid:disk.CopyValid) ||
            disk.PartitionBytes!=s.Capacity || !name.EndsWith(".img",StringComparison.OrdinalIgnoreCase) ||
            s.NativeHistoryStartXid!=null || s.NativeHistoryKey!=null ||
            !Separate(disk,s.ContainerId,s.VolumeId) || !Separate(disk,s.NativeContainerId,s.NativeVolumeId))
            return false;
        static bool Complete(string? value)=>Digest(value) && value==value!.ToUpperInvariant() && value.Any(c=>c!='0');
        if(s.NativePreviousSha256 is {} prior && (!Complete(prior) || prior==s.NativeDiskSha256 ||
            prior==s.NativeSha256 || prior==s.WorkspaceSha256))return false;
        if(!detached)return s.NativeDiskSha256==null;
        return Complete(s.NativeDiskSha256) && Complete(s.NativeSha256) && Complete(s.WorkspaceSha256) &&
            s.NativeDiskSha256!=s.NativeSha256 && s.NativeDiskSha256!=s.WorkspaceSha256 &&
            s.NativeSha256!=s.WorkspaceSha256;
    }

    /// <summary>Identifies a full disk publication. NativeSha256 covers
    /// only APFS bytes. NativeDiskSha256 covers all bytes of the .img.</summary>
    public static bool HasDiskPublication(DriveStatus status)=>
        status.NativeDisk!=null && HasPublicationReceipt(status);
}

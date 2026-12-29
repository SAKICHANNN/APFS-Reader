using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

/// <summary>
/// Creates a new local volume. Its empty template and append-only recovery
/// log remain usable independently of the staged APFS file. No existing
/// target, physical device, writeback or privileged process is supported.
/// </summary>
public static partial class NativeVolumes
{
    public static IReadOnlyList<int> SizesMiB {get;}=Array.AsReadOnly<int>([4,16,64,128,192,512,1024,4096,16384,65536]);
    public static long CapacityBytes(int mib)
    {
        if(!SizesMiB.Contains(mib))throw new ArgumentException($"可写新卷支持 {string.Join("、",SizesMiB)} MiB。");
        int pages=ChunkActiveImage.Supports((long)mib<<20)?
            ChunkLayout.For(mib).PayloadPages:VolumeTransaction.PayloadPages(mib);
        return (long)pages*BlankVolumeAdmission.Page;
    }

    /// <summary>Largest file in a new empty drive, including room for its name.</summary>
    public static long MaxFileBytes(int mib)=>CapacityBytes(mib)-BlankVolumeAdmission.Page;

    public const int MaxEntries=BlankVolumeAdmission.MaxItems;

    /// <summary>
    /// Smallest new flat image with room for these logical file lengths
    /// and additional folders, or null when no offered size is large enough.
    /// This checks the file budget only. Names, metadata and local disk
    /// space are still validated separately.
    /// </summary>
    public static int? MinimumImageMiB(ReadOnlySpan<long> lengths,int folders=0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(folders);
        if(folders>MaxEntries || lengths.Length>MaxEntries-folders)return null;
        long pages=folders+lengths.Length;
        // At most 1,536 lengths, even if each input is long.MaxValue.
        // Sum page counts before comparing them to avoid byte overflow.
        foreach(long length in lengths)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            pages+=BlankVolumeAdmission.Pages(length);
        }
        foreach(int size in SizesMiB)
            if(CapacityBytes(size)/BlankVolumeAdmission.Page>=pages)return size;
        return null;
    }

    // Space needed at creation. Journaling later edits can consume more.
    public static long MinimumFreeBytes(int mib)=>MinimumFreeBytes(mib,false);

    // Always charge the complete writable stage and recovery journal.
    // A continuation has no blank. Even a sparse stage is charged in full.
    public static long MinimumFreeBytes(int mib,bool continuing)
    {
        long budget=CapacityBytes(mib);
        // Each full 64 KiB data chunk occupies 17 journal pages. A
        // partial chunk can cost at most one extra page per file, already
        // charged by the admission policy as the per-name page. The 18 MiB
        // allowance covers a framed 16 MiB manifest, header and seal.
        long framed=checked(budget+(budget/WorkspaceData.Page)*4096);
        long image=(long)mib<<20;
        long prefix=FreshImageFile.SeedAllowance(image);
        long seed=continuing?0:prefix==0?image:prefix;
        return checked(image+seed+(18L<<20)+4096+framed+FreshImageFile.ReserveBytes);
    }
    // The worker has already read and verified the base or previous image.
    // Recheck the stage, complete first journal and reserve together. Free
    // space may have changed during a long seed creation or history replay.
    internal static long MinimumPreparationBytes(long bytes,NativeDiskLayout? disk=null)
    {
        if(!SizesMiB.Any(size=>((long)size<<20)==bytes))
            throw new InvalidDataException("镜像容量不在可写范围内。");
        int mib=(int)(bytes>>20);
        long total=MinimumFreeBytes(mib,true);
        if(disk==null)return total;
        disk.Check();
        if(disk.PartitionBytes!=bytes || !DiskSizesMiB.Contains(mib))
            throw new InvalidDataException("磁盘分区与底本大小不一致。");
        return checked(total+disk.DiskBytes-bytes);
    }

    internal static void PreviewPreparation(string path,string workspace,long bytes,NativeDiskLayout? disk=null)
    {
        if(workspace!=WorkspacePath(path))throw new InvalidDataException("工作区与目标镜像不匹配。");
        long required=checked(MinimumPreparationBytes(bytes,disk)-FreshImageFile.ReserveBytes);
        WorkspaceFileGuard.CheckPath(workspace);
        if(disk==null)WorkspaceFileGuard.PreviewImage(path,required);
        else WorkspaceFileGuard.PreviewDisk(path,disk,required);
        WorkspaceFileGuard.PreviewWorkspace(workspace,required);
    }

    public static string BasePath(string path)=>path+".base.apfs";
    public static string WorkspacePath(string path)=>path+".apfswork";

    // No probe files. Open and pin each ancestor on a fixed NTFS volume,
    // require all three names vacant, and ask for FILE_ADD_FILE on the parent.
    // Creation and publication still use their own exclusive NTFS operations.
    public static void Preview(string path,int mib)
    {
        long required=MinimumFreeBytes(mib)-FreshImageFile.ReserveBytes;
        string seed=BasePath(path),log=WorkspacePath(path);
        WorkspaceFileGuard.CheckImagePath(path);
        WorkspaceFileGuard.CheckImagePath(seed);
        WorkspaceFileGuard.CheckPath(log);
        // Seed, full writable stage, initial workspace, journal reserve and extra
        // headroom. Further journal growth is controlled by WorkspaceTree.
        WorkspaceFileGuard.PreviewImage(path,required);
        WorkspaceFileGuard.PreviewImage(seed,required);
        WorkspaceFileGuard.PreviewWorkspace(log,required);
    }

    // Runs inline on the producer, before Commit. Never hold back a
    // notification for a timer after a new volume may already be active.
    internal sealed class SeedProgress(IProgress<string> sink):IProgress<ScanProgress>
    {
        string last="";
        int previous=-1;
        long reported;
        public void Report(ScanProgress value)
        {
            string? stage=value.Step switch
            {
                "写入新镜像"=>"写入空白底本",
                "回读新镜像并核对 SHA-256"=>"回读空白底本并核对 SHA-256",
                _=>null
            };
            if(stage==null || value.Total is not long total || total<=0 ||
                value.Count<0 || value.Count>total || value.PercentOnly)return;
            int percent=(int)(100m*value.Count/total);
            long now=Environment.TickCount64;
            if(last==stage && (percent<=previous || percent<100 && now-reported<500))return;
            last=stage;
            previous=percent;
            reported=now;
            sink.Report($"正在{stage}  ·  {percent}%");
        }
    }

    public static Task<DriveStatus> StartAsync(string path,int sizeMiB,string label,char letter,
        CancellationToken cancel=default,IProgress<string>? progress=null)=>
        StartCoreAsync(path,sizeMiB,label,letter,null,cancel,progress);

    static async Task<DriveStatus> StartCoreAsync(string path,int sizeMiB,string label,char letter,
        NativePrevious? previous,CancellationToken cancel,IProgress<string>? progress,NativeDiskLayout? disk=null)
    {
        cancel.ThrowIfCancellationRequested();
        _=DrivePipe.Control(letter); // ordinary desktop identity, before any file is created
        if(!DriveLetters.Free(letter))throw new IOException("所选盘符已被占用。");
        if(MountRuntime.Version==null)throw new NotSupportedException("请先安装 WinFsp x64 和 .NET 配套组件。");
        string seed=BasePath(path),workspace=WorkspacePath(path);
        progress?.Report("正在检查本机卷、可用空间和三个文件名…");
        var result=await Task.Run(()=>
        {
            if(disk==null)Preview(path,sizeMiB);
            else
            {
                if(previous!=null && !DistinctDisks(previous.Expected,disk) || disk.PartitionBytes!=((long)sizeMiB<<20))
                    throw new ArgumentException("请选择新的独立磁盘镜像。");
                PreviewDisk(path,disk);
            }
            if(previous!=null)
            {
                progress?.Report("正在确认选中的成品仍是同一版本…");
                using var original=ReopenSource.Open(previous.Image,previous.Expected,cancel);
            }
            progress?.Report("正在创建并回读空白底本…");
            return NativeImages.CreateSeed(seed,sizeMiB,label,cancel,progress==null?null:new SeedProgress(progress));
        },cancel).ConfigureAwait(false);
        // If startup fails, keep any newly created files for inspection.
        // Never retry by opening an existing target as writable.
        var request=new DriveRequest
        {
            Images=[seed],Workspace=workspace,CreateWorkspace=true,Letter=letter,
            Partition=1,Checkpoint=1,ExpectedVolumeXid=1,CheckSpace=true,
            Volume=result.VolumeId,ExpectedContainer=result.ContainerId,
            NativeTarget=path,NativeBaseSha256=result.Sha256,Previous=previous,NativeDisk=disk
        };
        try{return await DriveController.StartAsync(request,cancel,progress).ConfigureAwait(false);}
        catch(OperationCanceledException) when(cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException($"已取消挂载。空白底本已创建，请保留 {seed} 和已生成的工作区。",cancel);
        }
        catch(Exception e)
        {
            throw new IOException($"请核对后台盘符并保留已创建的底本 {seed} 和工作区。{e.Message}",e);
        }
    }

    static bool Digest(string? value)=>value is {Length:64} && value.All(char.IsAsciiHexDigit);

    internal static void ValidateRequest(DriveRequest r,string[] images)
    {
        if(r.NativeDisk is {} disk)ValidateDiskRequest(r,disk);
        if(r.Previous is {PreserveHistory:true} previous)
        {
            ValidateContinuation(r,images,previous);
            return;
        }
        if(r.HistoryBytes!=null || r.NativeTarget is not {} path || !Digest(r.NativeBaseSha256) ||
            !r.CreateWorkspace || !r.CheckSpace || r.AllowPartial || r.ResourceStreams ||
            r.Device!=null || r.Demo || r.Snapshot!=null || r.Checkpoint!=1 ||
            r.Letter==null || r.Partition!=1 || r.ExpectedVolumeXid!=1 ||
            r.Volume==null || r.ExpectedContainer==null || r.ExpectedContainer==Guid.Empty ||
            r.Volume==r.ExpectedContainer || images.Length!=1 || images[0]!=BasePath(path) ||
            r.Workspace!=WorkspacePath(path))
            throw new ArgumentException("可写新卷必须绑定本次新建的底本、工作区、盘符和指定成品。");
        if(r.NativeDisk==null)WorkspaceFileGuard.CheckImagePath(path);
        WorkspaceFileGuard.CheckImagePath(images[0]);
        WorkspaceFileGuard.CheckPath(r.Workspace);
        if(r.Previous!=null)CheckPrevious(r,r.Previous);
    }

    internal static bool Ordinary(DriveStatus s)=>s is
        {NativeTargetName:null,NativeDisk:null,NativeDiskSha256:null,NativeContainerId:null,NativeVolumeId:null,NativeXid:null,
         NativeGeneration:null,NativeCapacityBytes:null,NativeFreeBytes:null,NativeSha256:null,NativePreviousSha256:null,NativeHistoryStartXid:null,NativeHistoryKey:null};

    internal static bool Ready(DriveRequest r,DriveStatus s)=>r.NativeTarget==null?Ordinary(s):
        Valid(s,false) && s.NativeDisk==r.NativeDisk && s.NativeTargetName==Path.GetFileName(r.NativeTarget) &&
        (r.Previous is {PreserveHistory:true} continued?Continued(continued,s):
            r.Previous is {} previous?Imported(previous,s):
            s.NativePreviousSha256==null && s.NativeGeneration==0 && s.NativeXid==1 &&
            s.WorkspaceGeneration==0 && s.WorkspaceBytes==4096);

    internal static bool Same(DriveStatus a,DriveStatus b)=>Ordinary(a)?Ordinary(b):
        a.NativeDisk==b.NativeDisk && a.NativePreviousSha256==b.NativePreviousSha256 && a.NativeHistoryStartXid==b.NativeHistoryStartXid &&
        a.NativeTargetName==b.NativeTargetName && a.NativeContainerId==b.NativeContainerId &&
        a.NativeVolumeId==b.NativeVolumeId && a.NativeCapacityBytes==b.NativeCapacityBytes &&
        a.Capacity==b.Capacity && a.SourceName==b.SourceName && a.VolumeName==b.VolumeName &&
        a.NativeXid<=b.NativeXid && a.NativeGeneration<=b.NativeGeneration &&
        a.WorkspaceGeneration<=b.WorkspaceGeneration && a.WorkspaceBytes<=b.WorkspaceBytes;

    internal static bool Valid(DriveStatus s,bool detached)
    {
        if(s.PublishedWorkspace && (!Ordinary(s) || s.SourceKind!="image" || s.ReadOnly || s.DeviceWorkspace!=null ||
            s.ResourceStreams || s.Snapshot!=null || s.VolumeXid is <2 or >int.MaxValue ||
            s.Checkpoint!=s.VolumeXid || s.Partition!=1 || !SizesMiB.Any(size=>((long)size<<20)==s.Capacity)))
            return false;
        if(Ordinary(s))return true;
        if(s is not {SourceKind:"image",ReadOnly:false,ResourceStreams:false,NeedsAttention:false,
            Snapshot:null,Partition:1,DeviceWorkspace:null,RecoveredTailBytes:0,WorkspaceGeneration:>=0,
            WorkspaceBytes:>=4096,WorkspaceFreeBytes:>=0,VolumeSerialNumber:>0,Letter:>='D' and <='Z',HostPid:>0,
            NativeGeneration:>=0,NativeXid:>=1,NativeCapacityBytes:>0,NativeFreeBytes:>=0} ||
            s.SessionId==Guid.Empty || s.StartedUtc==default || s.WorkspaceBytes%4096!=0 ||
            (s.WorkspaceGeneration==0?s.WorkspaceBytes!=4096:s.WorkspaceGeneration>(s.WorkspaceBytes-4096)/8192) ||
            s.NativeFreeBytes>s.WorkspaceFreeBytes || string.IsNullOrWhiteSpace(s.VolumeName) ||
            s.NativeTargetName is not {Length:>4} name || Path.GetFileName(name)!=name ||
            name.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
            !DiskStatus(s,name,detached) ||
            s.WorkspaceName!=WorkspacePath(name) || s.NativeContainerId==null || s.NativeVolumeId==null ||
            !SizesMiB.Any(m=>s.Capacity==((long)m<<20) && s.NativeCapacityBytes==CapacityBytes(m)) ||
            s.NativeFreeBytes>s.NativeCapacityBytes || s.NativeGeneration>s.WorkspaceGeneration ||
            !Lineage(s,detached))
            return false;
        if(s.NativeHistoryKey!=null && (!detached ||
            !HistoryMatches(s.NativeHistoryKey,s.NativeXid.Value,s.Capacity,s.NativeSha256)))
            return false;
        if(detached && s.NativeHistoryStartXid!=null && RequiresHistoryKey(s.NativeXid.Value,s.Capacity) &&
            s.NativeHistoryKey==null)return false;
        return detached?Digest(s.NativeSha256) && Digest(s.WorkspaceSha256) &&
            s.NativeGeneration==s.WorkspaceGeneration:s.NativeSha256==null && s.WorkspaceSha256==null;
    }

    internal static DriveStatus Describe(DriveStatus status,WritableImage image,WorkspaceTree tree,bool detached)
    {
        var current=image.State;
        var budget=tree.AdmissionSpace??throw new IOException("可写新卷缺少空间配额。");
        var result=status with
        {
            NativeTargetName=image.Name,NativeContainerId=image.ContainerId,NativeVolumeId=image.Volume,
            NativeXid=current.Xid,NativeGeneration=current.Generation,
            NativeCapacityBytes=budget.CapacityBytes,
            NativeFreeBytes=Math.Min(status.WorkspaceFreeBytes??0,budget.RemainingBytes),
            NativeSha256=detached?current.Sha256:null,
            NativeDisk=image.Disk,NativeDiskSha256=detached?image.DiskSha256:null,
            NativeHistoryKey=detached && image.Disk==null?image.HistoryForPublication():null
        };
        if(!Valid(result,detached))throw new IOException("无法核实新卷的保存状态。请保留底本和工作区。");
        return result;
    }
}

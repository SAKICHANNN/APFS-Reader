using Apfs.Core;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

// Only the manager and worker see full local paths. DriveStatus never
// advertises a source path to other callers inspecting the drive list.
internal sealed record NativePrevious(string Image,ReopenReceipt Expected,bool PreserveHistory=false,
    string? HistoryKey=null);

/// <summary>A checked publication selected with the SHA-256 retained at detach.
/// The worker independently reopens and verifies it before import.</summary>
public sealed class NativeResumePlan
{
    internal NativePrevious Previous {get;}
    internal NativeResumePlan(NativePrevious previous,int files,int folders,long dataBytes,long remainingBytes)
    {
        Previous=previous;
        Files=files;
        Folders=folders;
        DataBytes=dataBytes;
        RemainingBytes=remainingBytes;
    }
    public string Image=>Previous.Image;
    /// <summary>All bytes in the selected file, including GPT if present.</summary>
    public string Sha256=>Previous.Expected.Sha256;
    public NativeDiskLayout? Disk=>Previous.Expected.Disk?.Layout;
    public string? PartitionSha256=>Previous.Expected.Disk?.PartitionSha256;
    public int MiB=>checked((int)(Previous.Expected.Bytes>>20));
    public int Xid=>Previous.Expected.Xid;
    public bool CanReplayHistory=>Disk==null && NativeVolumes.Replayable(Xid,Previous.Expected.Bytes);
    public bool NeedsHistoryKey=>Disk==null && NativeVolumes.RequiresHistoryKey(Xid,Previous.Expected.Bytes);
    public bool CanContinueWith(string? historyKey)=>Disk==null && (CanReplayHistory?historyKey==null:
        NativeVolumes.HistoryMatches(historyKey,Xid,Previous.Expected.Bytes,Sha256));
    public string Label=>Previous.Expected.Label;
    public int Files {get;}
    public int Folders {get;}
    public long DataBytes {get;}
    /// <summary>Remaining 4 KiB budget after accounting for file tails and names.</summary>
    public long RemainingBytes {get;}
}

public static partial class NativeVolumes
{
    /// <summary>Use a digest recorded at successful detach. A newly calculated
    /// digest of the file being opened is not an independent reference.</summary>
    public static NativeResumePlan InspectPrevious(string image,string expected,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        if(!Digest(expected))throw new ArgumentException("请提供上次卸载时保存的完整镜像 SHA-256。");
        WorkspaceFileGuard.CheckImagePath(image);
        return ReopenSource.InspectPrevious(image,expected.ToUpperInvariant(),cancel);
    }

    public static void PreviewResume(NativeResumePlan plan,string path)
    {
        ArgumentNullException.ThrowIfNull(plan);
        Separate(plan.Image,path,plan.Disk!=null);
        if(plan.Disk is {} disk)PreviewDisk(path,plan.MiB,disk.SectorBytes);
        else Preview(path,plan.MiB);
    }

    public static Task<DriveStatus> ResumeAsync(NativeResumePlan plan,string path,char letter,
        CancellationToken cancel=default,IProgress<string>? progress=null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        Separate(plan.Image,path,plan.Disk!=null);
        var next=plan.Disk is {} disk?NativeDiskLayout.New(disk.SectorBytes,disk.PartitionBytes):null;
        return StartCoreAsync(path,plan.MiB,plan.Label,letter,plan.Previous,cancel,progress,next);
    }

    static void Separate(string previous,string target,bool disk=false)
    {
        if(disk)
        {
            WorkspaceFileGuard.CheckDiskPath(previous);
            WorkspaceFileGuard.CheckDiskPath(target);
        }
        else
        {
            WorkspaceFileGuard.CheckImagePath(previous);
            WorkspaceFileGuard.CheckImagePath(target);
        }
        if(previous.Equals(target,StringComparison.OrdinalIgnoreCase) ||
            previous.Equals(BasePath(target),StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("新镜像及配套底本必须与上次保存的镜像分开。");
    }

    static void CheckPrevious(DriveRequest request,NativePrevious previous)
    {
        Separate(previous.Image,request.NativeTarget!,request.NativeDisk!=null);
        if(previous.HistoryKey!=null || previous.Expected is not {Xid:>=2} p ||
            (p.Disk==null)!=(request.NativeDisk==null) || !Digest(p.Sha256) ||
            p.Sha256!=p.Sha256.ToUpperInvariant() || string.IsNullOrWhiteSpace(p.Label) ||
            p.Label.Length>255 || WindowsNames.HasDisplayControl(p.Label) ||
            p.Label.AsSpan().ContainsAny('/','\\',':') || p.Label.Trim()!=p.Label ||
            !SizesMiB.Any(size=>((long)size<<20)==p.Bytes) ||
            new HashSet<Guid>{Guid.Empty,request.ExpectedContainer!.Value,request.Volume!.Value,
                p.ContainerId,p.VolumeId}.Count!=5 ||
            p.Sha256.Equals(request.NativeBaseSha256,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请核对已保存镜像、底本和本次工作区的身份。");
    }

    static bool Imported(NativePrevious previous,DriveStatus status)
    {
        var p=previous.Expected;
        return ImportedDisk(p,status) && status.NativeHistoryStartXid==null &&
            p.Bytes==status.Capacity && p.Label==status.VolumeName &&
            p.Sha256==status.NativePreviousSha256 && status.NativeGeneration==1 && status.NativeXid==2 &&
            status.WorkspaceGeneration==1 && status.WorkspaceBytes>=12288 &&
            new HashSet<Guid>{Guid.Empty,p.ContainerId,p.VolumeId,status.ContainerId,status.VolumeId,
                status.NativeContainerId!.Value,status.NativeVolumeId!.Value}.Count==7;
    }
}

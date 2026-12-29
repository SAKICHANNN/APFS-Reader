using Apfs.Device;
using Apfs.Mount;

namespace Apfs.Reader;

/// <summary>
/// Read-only partition and separate NTFS journal. PartitionNumber is the
/// actual GPT number. DriveStatus.Partition remains the view ordinal.
/// No hardware token, device serial or full local path crosses this boundary.
/// </summary>
public sealed record DeviceWorkspaceProof(Guid PartitionId,int PartitionNumber,long PartitionBytes,
    string IndexSha256,string BindingSha256,string IdentitySha256,string OpeningWorkspaceSha256);

internal static class DeviceWorkspace
{
    static bool Digest(string? value)=>value is {Length:64} && value.All(char.IsAsciiHexDigit) &&
        value.Any(c=>c!='0') && value==value.ToUpperInvariant();

    internal static void Validate(DriveRequest r)
    {
        if(r.PartitionIndex==null && r.ExpectedIndex==null && r.ExpectedWorkspace==null &&
            (r.Device==null || r.Workspace==null))return;
        if(r.Device==null || r.Volume is null || r.Volume==Guid.Empty || r.PartitionIndex==null ||
            r.ExpectedIndex==null || r.Workspace==null || r.CreateWorkspace!=(r.ExpectedWorkspace==null) ||
            r.Partition!=null || r.Snapshot!=null || r.AllowPartial || r.ResourceStreams ||
            r.NativeTarget!=null || r.NativeBaseSha256!=null || r.Previous!=null || r.HistoryBytes!=null || r.Demo || r.Images.Length!=0)
            throw new ArgumentException("设备工作区须选择当前卷、分区索引和独立保存的索引摘要。重开还需上次卸载的工作区摘要。");
        // An interactive selection binds all three fields. Never permit a
        // stand-alone checkpoint selector, including on the worker boundary.
        if((r.Checkpoint!=null || r.ExpectedContainer!=null || r.ExpectedVolumeXid!=null) &&
            (r.Checkpoint is not >0 || r.ExpectedContainer==null || r.ExpectedContainer==Guid.Empty ||
             r.ExpectedVolumeXid is not >0 || r.ExpectedVolumeXid>r.Checkpoint))
            throw new ArgumentException("设备工作区须核对完整的当前容器、检查点和卷版本。");
        _=PartitionIndexFile.ExpectedBytes(r.Device.Size);
        DriveRequest.ValidateDeviceWorkspace(r.Volume.Value,r.PartitionIndex,r.ExpectedIndex,
            r.Workspace,r.CreateWorkspace,r.ExpectedWorkspace);
    }

    // A device that reports a writable Windows view must always carry a full
    // local-only proof. No compatibility fallback to the legacy image protocol.
    internal static bool Valid(DriveStatus s,bool detached)
    {
        if(s.DeviceWorkspace is not {} p)return s.SourceKind!="device" || s.ReadOnly && s.WorkspaceName==null;
        if(s is not {SourceKind:"device",Partition:1,ReadOnly:false,ResourceStreams:false,NeedsAttention:false,
            Snapshot:null,RecoveredTailBytes:0,Checkpoint:>0,VolumeXid:>0,WorkspaceBytes:>=4096,
            WorkspaceGeneration:>=0,WorkspaceFreeBytes:>=0,Capacity:>0,VolumeSerialNumber:>0,
            Letter:>='D' and <='Z',HostPid:>0} ||
            !NativeVolumes.Ordinary(s) || s.SessionId==Guid.Empty || s.VolumeId==Guid.Empty ||
            s.ContainerId==Guid.Empty || s.StartedUtc==default || s.VolumeXid>s.Checkpoint ||
            string.IsNullOrWhiteSpace(s.SourceName) || string.IsNullOrWhiteSpace(s.WorkspaceName) ||
            s.WorkspaceName!=Path.GetFileName(s.WorkspaceName) ||
            !s.WorkspaceName.EndsWith(".apfswork",StringComparison.OrdinalIgnoreCase) ||
            p.PartitionId==Guid.Empty || p.PartitionNumber is <1 or >16384 ||
            p.PartitionBytes is <4096 or >(16L<<40) || p.PartitionBytes%512!=0 || s.Capacity>p.PartitionBytes ||
            !Digest(p.IndexSha256) || !Digest(p.BindingSha256) || !Digest(p.IdentitySha256) ||
            !Digest(p.OpeningWorkspaceSha256) ||
            s.WorkspaceBytes%4096!=0 || (s.WorkspaceGeneration==0?s.WorkspaceBytes!=4096:
                s.WorkspaceGeneration>(s.WorkspaceBytes-4096)/8192))return false;
        if(!detached)return s.WorkspaceSha256==null;
        return Digest(s.WorkspaceSha256) && s.ActiveReads==0 && s.OpenReadHandles==0 && s.Errors==0 &&
            (s.WorkspaceGeneration>0 || p.OpeningWorkspaceSha256==s.WorkspaceSha256);
    }

    internal static bool Ready(DriveRequest r,DriveStatus s)
    {
        if(!Valid(s,false))return false;
        if(r.PartitionIndex==null)
            return s.DeviceWorkspace==null && (r.Device!=null)==(s.SourceKind=="device");
        return r.Device is {} d && s.DeviceWorkspace is {} p && r.CheckSpace &&
            s.Errors==0 && p.PartitionId==d.PartitionId && p.PartitionNumber==d.PartitionNumber && p.PartitionBytes==d.Size &&
            s.VolumeId==r.Volume && s.WorkspaceName==Path.GetFileName(r.Workspace) &&
            (r.Checkpoint==null || r.Checkpoint==s.Checkpoint && r.ExpectedContainer==s.ContainerId &&
                r.ExpectedVolumeXid==s.VolumeXid) &&
            p.IndexSha256==r.ExpectedIndex &&
            (r.CreateWorkspace?s.WorkspaceGeneration==0 && s.WorkspaceBytes==4096:
                p.OpeningWorkspaceSha256==r.ExpectedWorkspace);
    }

    internal static bool Same(DriveStatus a,DriveStatus b)
    {
        if(a.DeviceWorkspace!=b.DeviceWorkspace || a.SourceKind!=b.SourceKind)return false;
        if(a.DeviceWorkspace==null)return true;
        return a.StartedUtc==b.StartedUtc && a.SourceName==b.SourceName && a.VolumeName==b.VolumeName &&
            a.Capacity==b.Capacity && a.Partition==b.Partition && a.WorkspaceGeneration<=b.WorkspaceGeneration &&
            (a.WorkspaceGeneration==b.WorkspaceGeneration?a.WorkspaceBytes==b.WorkspaceBytes:
                a.WorkspaceBytes<b.WorkspaceBytes &&
                b.WorkspaceGeneration-a.WorkspaceGeneration<=(b.WorkspaceBytes-a.WorkspaceBytes)/8192);
    }
}

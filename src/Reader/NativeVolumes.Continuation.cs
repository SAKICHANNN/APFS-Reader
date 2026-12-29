using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

public static partial class NativeVolumes
{
    // Keep clone/import and history continuation separate. Only continuation
    // requires an independently verified predecessor to remain pinned until
    // release, and only it can give the NEW file its source's two UUIDs.
    static bool SupportedHistory(long bytes)=>SizesMiB.Any(size=>((long)size<<20)==bytes);

    internal static bool HistoryMatches(string? text,int xid,long bytes,string? sha)=>
        ChunkActiveImage.Supports(bytes)?ChunkVolume.MatchesHistoryKey(text,xid,bytes,sha):
            VolumeTransaction.MatchesHistoryKey(text,xid,bytes,sha);

    internal static bool Replayable(int xid,long bytes)=>
        xid is >=2 and <=VolumeTransaction.LastReplayableXid &&
        SupportedHistory(bytes);

    internal static bool RequiresHistoryKey(int xid,long bytes)=>
        xid is >VolumeTransaction.LastReplayableXid and <int.MaxValue &&
        SupportedHistory(bytes);

    public static void PreviewContinuation(NativeResumePlan plan,string path,string? historyKey=null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if(plan.Disk!=null)throw new NotSupportedException("整盘文件只能另存新版本。");
        if(!plan.CanContinueWith(historyKey))
            throw new NotSupportedException(plan.NeedsHistoryKey?
                "请提供上次成功卸载时独立保存的接续凭据，或者用“继续编辑”生成独立新卷。":
                $"接续支持 {string.Join("、",SizesMiB)} MiB。检查点 2 至 7 只需整卷摘要，不能附加接续凭据。");
        Separate(plan.Image,path);
        WorkspaceFileGuard.CheckPath(WorkspacePath(path));
        // There is no blank template and no imported payload in this mode.
        long required=checked(MinimumFreeBytes(plan.MiB,true)-FreshImageFile.ReserveBytes);
        WorkspaceFileGuard.PreviewImage(path,required);
        WorkspaceFileGuard.PreviewWorkspace(WorkspacePath(path),required);
    }

    internal static DriveRequest ContinuationRequest(NativeResumePlan plan,string path,char letter,string? historyKey=null)
    {
        var p=plan.Previous.Expected;
        return new DriveRequest
        {
            Images=[plan.Image],Workspace=WorkspacePath(path),CreateWorkspace=true,Letter=letter,
            Partition=1,Checkpoint=(ulong)p.Xid,ExpectedVolumeXid=(ulong)p.Xid,CheckSpace=true,
            Volume=p.VolumeId,ExpectedContainer=p.ContainerId,NativeTarget=path,NativeBaseSha256=p.Sha256,HistoryBytes=p.Bytes,
            Previous=plan.Previous with{PreserveHistory=true,HistoryKey=historyKey}
        }.Validate(false);
    }

    /// <summary>Keep identity and retained checkpoints on a new, independent path.
    /// Keep the predecessor and successor separate. They share both UUIDs.</summary>
    public static async Task<DriveStatus> ContinueAsync(NativeResumePlan plan,string path,char letter,
        CancellationToken cancel=default,IProgress<string>? progress=null,string? historyKey=null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        cancel.ThrowIfCancellationRequested();
        _=DrivePipe.Control(letter);
        if(!DriveLetters.Free(letter))throw new IOException("所选盘符已被占用。");
        if(MountRuntime.Version==null)throw new NotSupportedException("请先安装 WinFsp x64 和 .NET 配套组件。");
        progress?.Report("正在核对原件、保存位置和工作区文件名…");
        await Task.Run(()=>PreviewContinuation(plan,path,historyKey),cancel).ConfigureAwait(false);
        var request=ContinuationRequest(plan,path,letter,historyKey);
        try{return await DriveController.StartAsync(request,cancel,progress).ConfigureAwait(false);}
        catch(OperationCanceledException) when(cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException("已取消接续。请保留来源镜像及已生成的工作区。",cancel);
        }
        catch(Exception e)
        {
            throw new IOException($"请核对后台盘符并保留来源镜像和工作区。{e.Message}",e);
        }
    }

    // This only checks the format and correlation of an already returned
    // release receipt. It does not authenticate an image or its provenance.
    public static bool HasPublicationReceipt(DriveStatus status)=>status is
        {NativeTargetName:not null,ActiveReads:0,OpenReadHandles:0,Errors:0} &&
        Valid(status,true) && DriveController.ValidReceipt(status,true);

    public static void CheckContinuationPaths(string target)
    {
        WorkspaceFileGuard.CheckImagePath(target);
        WorkspaceFileGuard.CheckPath(WorkspacePath(target));
    }

    static void ValidateContinuation(DriveRequest r,string[] images,NativePrevious previous)
    {
        if(r.NativeTarget is not {} target || previous.Expected is not {Disk:null} p || r.NativeDisk!=null || r.HistoryBytes!=p.Bytes ||
            !(Replayable(p.Xid,p.Bytes)?previous.HistoryKey==null:
                HistoryMatches(previous.HistoryKey,p.Xid,p.Bytes,p.Sha256)) ||
            !r.CreateWorkspace || !r.CheckSpace || r.AllowPartial || r.ResourceStreams ||
            r.Device!=null || r.Demo || r.Snapshot!=null || r.PartitionIndex!=null ||
            r.ExpectedWorkspace!=null || r.ExpectedIndex!=null || r.Letter==null || r.Partition!=1 ||
            r.Checkpoint!=(ulong)p.Xid || r.ExpectedVolumeXid!=r.Checkpoint ||
            r.ExpectedContainer!=p.ContainerId || r.Volume!=p.VolumeId ||
            p.ContainerId==Guid.Empty || p.VolumeId==Guid.Empty || p.VolumeId==p.ContainerId ||
            images.Length!=1 || images[0]!=previous.Image || r.Workspace!=WorkspacePath(target) ||
            !Digest(p.Sha256) || p.Sha256!=p.Sha256.ToUpperInvariant() || r.NativeBaseSha256!=p.Sha256 ||
            string.IsNullOrWhiteSpace(p.Label) || p.Label.Length>255 || WindowsNames.HasDisplayControl(p.Label) ||
            p.Label.AsSpan().ContainsAny('/','\\',':') || p.Label.Trim()!=p.Label)
            throw new ArgumentException("接续请求必须与独立保存的镜像摘要、卷、检查点和新路径一致。");
        Separate(previous.Image,target);
        WorkspaceFileGuard.CheckPath(r.Workspace);
    }

    static bool Continued(NativePrevious previous,DriveStatus s)
    {
        var p=previous.Expected;
        return s.NativeHistoryStartXid==p.Xid && s.NativeXid==p.Xid && s.NativeGeneration==0 &&
            s.Checkpoint==(ulong)p.Xid && s.VolumeXid==s.Checkpoint && s.WorkspaceGeneration==0 &&
            s.WorkspaceBytes==4096 && p.Sha256==s.NativePreviousSha256 &&
            s.SourceName==Path.GetFileName(previous.Image) && s.VolumeName==p.Label && p.Bytes==s.Capacity &&
            s.ContainerId==p.ContainerId && s.VolumeId==p.VolumeId && s.NativeContainerId==s.ContainerId &&
            s.NativeVolumeId==s.VolumeId;
    }

    static bool Lineage(DriveStatus s,bool detached)
    {
        if(s.NativeHistoryStartXid is {} start)
        {
            if(!(Replayable(start,s.Capacity) || RequiresHistoryKey(start,s.Capacity)) ||
                s.NativePreviousSha256 is not {} prior || !Digest(prior) ||
                prior!=prior.ToUpperInvariant() || s.ContainerId==Guid.Empty || s.VolumeId==Guid.Empty ||
                s.ContainerId==s.VolumeId || s.NativeContainerId!=s.ContainerId || s.NativeVolumeId!=s.VolumeId ||
                s.Checkpoint!=(ulong)start || s.VolumeXid!=s.Checkpoint || s.NativeXid<start ||
                s.SourceName is not {Length:>5} source || !source.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(source)!=source || source.IndexOfAny(Path.GetInvalidFileNameChars())>=0 ||
                (long)s.NativeXid!.Value-start>s.NativeGeneration || (s.NativeXid==start)!=(s.NativeGeneration==0))
                return false;
            return !detached || (s.NativeGeneration==0)==prior.Equals(s.NativeSha256,StringComparison.OrdinalIgnoreCase);
        }
        if(s.NativePreviousSha256 is {} imported && (!Digest(imported) || imported!=imported.ToUpperInvariant() ||
            s.NativeXid is not >=2 || s.NativeGeneration is not >=1 ||
            imported.Equals(s.NativeSha256,StringComparison.OrdinalIgnoreCase)))return false;
        return s.Checkpoint==1 && s.VolumeXid==1 && s.SourceName==BasePath(s.NativeTargetName!) &&
            new HashSet<Guid>{Guid.Empty,s.ContainerId,s.VolumeId,s.NativeContainerId!.Value,s.NativeVolumeId!.Value}.Count==5 &&
            (long)s.NativeXid!.Value-1<=s.NativeGeneration && (s.NativeXid==1)==(s.NativeGeneration==0);
    }
}

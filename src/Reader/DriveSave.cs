using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Apfs.Mount;
using Apfs.Reader.Images;
using Apfs.Reader.Transactions;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Reader;

/// <summary>仅在宿主正常退出后交付。另存时必须将 Status.WorkspaceSha256 作为预期摘要。</summary>
public sealed record DetachedWorkspace(DriveStatus Status,string Image,string Workspace);

// Host-private binding, created from the validated startup request and the
// held session. No client path (including a save destination) is accepted.
internal sealed record DriveSave(string Image,string Workspace,string Identity)
{
    internal void CheckSource(DriveStatus status,Session session,WorkspaceTree tree,WorkspaceFileGuard pin)
    {
        DriveController.CheckSavePaths(status,Image,Workspace);
        var log=tree.CommittedLog;
        if(session.Failed || session.Device!=null || session.Mount!=null || session.Location!=Image ||
            session.SparseInfo!=null || session.ImageInfo!=null || session.SegmentFiles.Count!=0 ||
            session.ImageCheck?.StoredBytes!=status.Capacity || session.ImageFileBytes!=status.Capacity ||
            session.Layout is not [var partition] || partition.Start!=0 || partition.Length!=status.Capacity ||
            session.Active is not {} view || !ReferenceEquals(view.Partition,partition) ||
            view.Container.Uuid!=status.ContainerId || view.Container.Latest.Xid!=status.Checkpoint ||
            view.Container.Capacity!=status.Capacity || view.Selection.Historical ||
            view.Selection.Checkpoint.Xid!=status.Checkpoint || view.Selection.Volumes is not [var volume] ||
            session.Catalog is not {} catalog || !ReferenceEquals(catalog,tree.Catalog) ||
            !ReferenceEquals(volume,catalog.Volume) || volume.Uuid!=status.VolumeId ||
            volume.Name!=status.VolumeName || volume.Xid!=status.VolumeXid || catalog.Historical || catalog.Partial ||
            status.PublishedWorkspace!=ReopenSource.PublicationProfile(session) ||
            tree.Failed || !log.Owns(pin.Stream) || log.SourceIdentity!=Identity ||
            log.RecoveredTailBytes!=0 || log.Fingerprint==null)
            throw new IOException("镜像、分区、工作区或日志状态不符合要求。请保留工作区并核对来源。");
        if(status.PublishedWorkspace)WorkspaceProjection.Healthy(catalog,status.VolumeXid);
        else FreshWorkspace.Healthy(catalog);
        // NativeImages.Save reopens both inputs, verifies the entire log
        // against the final receipt and reconstructs the canonical image.
    }
}

public static partial class DriveController
{
    // No "detach" message at any stage. Older workers reject the first
    // packet. Only the final response contains paths, in a two-string array.
    internal const string SavePrepare="prepare-workspace-v1",SaveReady="ready-workspace-v1",
        SaveCommit="commit-workspace-v1",SaveDone="workspace-detached-v1",SaveRefused="workspace-refused-v1";
    const string Unconfirmed="工作区可能已卸载，但未能确认完整回执和后台退出。请保留原镜像和工作区日志，刷新盘符列表后再核对。";

    [DllImport("advapi32.dll",ExactSpelling=true)]
    static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll",ExactSpelling=true)]
    static extern bool GetTokenInformation(SafeAccessTokenHandle token,int kind,out int value,int size,out int returned);

    // In addition to CurrentUserOnly, the desktop session, executable and
    // retained process handle verified by DrivePipe, require an unelevated peer.
    static void OrdinaryPeer(Process peer)
    {
        const string error="请使用同一安装目录中以普通权限运行的本地程序交接工作区。";
        if(!OpenProcessToken(peer.SafeHandle,8,out var token))throw new IOException(error); // TOKEN_QUERY
        using(token)
            if(!GetTokenInformation(token,20,out int elevated,4,out int n) || n!=4 || elevated!=0 || peer.HasExited)
                throw new IOException(error); // TokenElevation
    }

    internal static bool IsSaveCandidate(DriveStatus s)
    {
        if(!LocalDrives.Valid(s) || !NativeVolumes.Ordinary(s) || s is not {SourceKind:"image",ReadOnly:false,ResourceStreams:false,NeedsAttention:false,
            Snapshot:null,DeviceWorkspace:null,Partition:1,RecoveredTailBytes:0,HostPid:>0,
            Letter:>='D' and <='Z',VolumeSerialNumber:>0,WorkspaceGeneration:>=0,WorkspaceBytes:>=4096} ||
            s.SessionId==Guid.Empty || s.ContainerId==Guid.Empty || s.VolumeId==Guid.Empty ||
            s.ContainerId==s.VolumeId || s.StartedUtc==default || string.IsNullOrWhiteSpace(s.VolumeName) ||
            s.VolumeXid!=s.Checkpoint ||
            (s.PublishedWorkspace?s.Checkpoint is <2 or >int.MaxValue:s.Checkpoint!=1) ||
            !(s.PublishedWorkspace?NativeVolumes.SizesMiB:NativeImages.SizesMiB).Any(mib=>s.Capacity==((long)mib<<20)) ||
            string.IsNullOrEmpty(s.SourceName) || Path.GetFileName(s.SourceName)!=s.SourceName ||
            !s.SourceName.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(s.WorkspaceName) || Path.GetFileName(s.WorkspaceName)!=s.WorkspaceName ||
            !s.WorkspaceName.EndsWith(".apfswork",StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    static void SaveSelection(DriveStatus s)
    {
        if(s.NativeTargetName!=null)throw new IOException("可写新卷在安全卸载时自动生成镜像。请直接卸载。");
        if(!IsSaveCandidate(s))
            throw new IOException("仅支持完整的单卷 .apfs 镜像和未受损的本地工作区。请核对当前卷和版本。");
    }

    internal static void CheckSavePaths(DriveStatus status,string image,string workspace)
    {
        SaveSelection(status);
        if(WorkspaceFileGuard.CheckImagePath(image)[^1]!=status.SourceName ||
            WorkspaceFileGuard.CheckPath(workspace)[^1]!=status.WorkspaceName ||
            new DriveInfo(image[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.CDRom or DriveType.Ram) ||
            new DriveInfo(workspace[..3]).DriveType!=DriveType.Fixed)
            throw new IOException("交接文件必须与所选镜像和工作区同名，且位于本机。");
    }

    static void MatchSave(DriveStatus expected,DriveStatus current)
    {
        SaveSelection(expected);
        SaveSelection(current);
        if(!SameDrive(expected,current) || expected.StartedUtc!=current.StartedUtc ||
            expected.SourceName!=current.SourceName || expected.VolumeName!=current.VolumeName ||
            expected.Capacity!=current.Capacity || expected.WorkspaceGeneration>current.WorkspaceGeneration ||
            expected.WorkspaceBytes>current.WorkspaceBytes || expected.WorkspaceSha256!=null)
            throw new IOException("交接所选的后台工作区身份或版本已变化，请刷新列表。");
    }

    internal static Message SaveOffer(Message request,DriveStatus current)
    {
        if(request is not {Kind:SavePrepare,Status:{} expected,Request:null,Text:null,Key:null} ||
            request.Id!=current.SessionId || current.WorkspaceSha256!=null)
            throw new IOException("工作区交接请求无效。");
        MatchSave(expected,current);
        return new(SaveReady,current.SessionId,Status:current);
    }

    internal static void ConfirmSave(Message decision,Guid id)
    {
        if(decision!=new Message(SaveCommit,id))
            throw new IOException("未收到本次工作区的交接确认。");
    }

    internal static DetachedWorkspace SaveReceipt(DriveStatus expected,DriveStatus final,string image,string workspace)
    {
        MatchSave(expected,final);
        CheckSavePaths(final,image,workspace);
        if(!LocalDrives.SameRevision(expected,final) || final.WorkspaceSha256==null || !ValidReceipt(final,true) ||
            final.OpenReadHandles!=0 || final.ActiveReads!=0)
            throw new IOException("工作区没有完整的卸载回执。请保留工作区日志。");
        return new(final,image,workspace);
    }

    internal static Message SaveAnswer(DriveStatus previous,DriveStatus final,DriveSave source)
    {
        var receipt=SaveReceipt(previous,final,source.Image,source.Workspace);
        return new(SaveDone,final.SessionId,Status:final,
            Text:JsonSerializer.Serialize(new[]{receipt.Image,receipt.Workspace}));
    }

    /// <summary>显式卸载可另存的工作区。不会代写镜像，也不会回退到普通卸载。</summary>
    public static Task<DetachedWorkspace> DetachWorkspaceAsync(DriveStatus expected,CancellationToken cancel=default)=>
        DetachForExportAsync(expected,cancel,null);

    internal static async Task<DetachedWorkspace> DetachForExportAsync(DriveStatus expected,CancellationToken cancel,
        Action<LocalExportSize>? preflight)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if(expected.LocalDrive!=(preflight!=null))throw new ArgumentException("Choose a destination for this local drive.");
        cancel.ThrowIfCancellationRequested();
        MatchSave(expected,expected);
        string name=Control(expected.Letter);
        if(!Exists(name))throw new IOException("原挂载已不在此盘符上。未卸载任何卷。");
        using var pipe=Client(name);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            using var peer=Verify(pipe,expected.HostPid);
            OrdinaryPeer(peer);
            return await ExchangeSave(pipe,expected,timeout.Token,async token=>
            {
                await peer.WaitForExitAsync(token).ConfigureAwait(false);
                return peer.ExitCode;
            },preflight).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(!cancel.IsCancellationRequested)
        {
            throw new IOException("工作区交接协商超时。未发送卸载确认，请刷新列表。");
        }
    }

    internal static async Task<DetachedWorkspace> ExchangeSave(Stream pipe,DriveStatus expected,
        CancellationToken cancel,Func<CancellationToken,Task<int>> waitForExit,Action<LocalExportSize>? preflight=null)
    {
        if(expected.LocalDrive!=(preflight!=null))throw new ArgumentException("Unexpected local drive handoff.");
        var id=expected.SessionId;
        await Send(pipe,new(SavePrepare,id,Status:expected),cancel).ConfigureAwait(false);
        var ready=await Receive(pipe,cancel).ConfigureAwait(false);
        if(ready.Kind is "error" or SaveRefused)
        {
            await Acknowledge(pipe,ready.Id).ConfigureAwait(false);
            throw new IOException("未确认卸载。请核对工作区及后台程序版本。"+ready.Text);
        }
        if(ready is not {Kind:SaveReady,Status:{WorkspaceSha256:null} current,Request:null,Key:null,Offer:null,Selected:null} ||
            expected.LocalDrive!=(ready.Text!=null) ||
            ready.Id!=id)throw new IOException("后台没有确认工作区交接，未发送卸载指令。");
        MatchSave(expected,current);
        cancel.ThrowIfCancellationRequested();
        if(preflight!=null)
        {
            preflight(LocalExportSize.Parse(ready.Text));
            cancel.ThrowIfCancellationRequested();
        }
        // After committing, wait for a definitive answer even if the UI closes.
        using var finish=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token=finish.Token;
        Message answer;
        try
        {
            await Send(pipe,new(SaveCommit,id),token).ConfigureAwait(false);
            answer=await Receive(pipe,token).ConfigureAwait(false);
            await Acknowledge(pipe,answer.Id).ConfigureAwait(false);
            if(answer is {Kind:SaveDone,Status:{} final,Text:{} text,Request:null,Key:null} && answer.Id==id &&
                JsonSerializer.Deserialize<string[]>(text) is [string image,string workspace])
            {
                var result=SaveReceipt(current,final,image,workspace);
                if(await waitForExit(token).ConfigureAwait(false)!=0)throw new IOException("后台未正常退出。");
                return result;
            }
        }
        catch(Exception ex){throw new IOException(Unconfirmed,ex);}
        if(answer is {Kind:SaveRefused,Status:null,Request:null,Key:null,Text:{Length:>0}} && answer.Id==id)
            throw new IOException("未执行卸载。"+answer.Text);
        throw new IOException(Unconfirmed);
    }
}

using System.IO.Pipes;
using System.Security.Cryptography;
using Apfs.Device;
using Apfs.Mount;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Reader;

/// <summary>
/// Management of per-user WinFsp hosts. An acknowledged mount outlives its
/// launching window, but never requires a service, persistent task or logon hook.
/// </summary>
public static partial class DriveController
{
    const string Worker="--drive-worker";
    public static bool IsWorker(string[] args)=>args.Length>0 && args[0]==Worker;

    public static Task<DriveStatus> StartAsync(DriveRequest request,CancellationToken cancel=default,
        IProgress<string>? progress=null)=>StartCoreAsync(request,null,cancel,progress);

    /// <summary>Reopen an existing image workspace only if every journal byte
    /// matches the digest retained from a previous clean disconnect.</summary>
    public static Task<DriveStatus> ReopenImageWorkspaceAsync(DriveRequest request,string expectedSha256,
        CancellationToken cancel=default,IProgress<string>? progress=null)=>
        StartCoreAsync(request,null,cancel,progress,expectedSha256??throw new ArgumentNullException(nameof(expectedSha256)));

    /// <summary>Mount a disconnected local drive read-only. A null check
    /// explicitly selects inspection without evidence of freshness.</summary>
    public static Task<DriveStatus> PreviewLocalAsync(string workspace,string? expectedSha256,char? letter=null,
        CancellationToken cancel=default,IProgress<string>? progress=null)=>
        StartCoreAsync(LocalPreviewOpen.Request(workspace,expectedSha256!=null,letter),null,cancel,progress,expectedSha256);

    /// <summary>Open an earlier committed step as a read-only drive. Supply
    /// the check for the entire current workspace, including later steps.</summary>
    public static Task<DriveStatus> PreviewEarlierLocalAsync(string workspace,string expectedSha256,long generation,
        char? letter=null,CancellationToken cancel=default,IProgress<string>? progress=null)=>
        StartCoreAsync(LocalPreviewOpen.Request(workspace,true,letter,generation),null,cancel,progress,expectedSha256);

    /// <summary>Read-only current contents. The callback also receives single-volume lists.
    /// The callback selects a zero-based row or returns null to decline.</summary>
    public static Task<DriveStatus> OpenReadOnlyAsync(DriveRequest request,ChooseReadOnlyVolume choose,
        CancellationToken cancel=default,IProgress<string>? progress=null)=>
        StartCoreAsync(request,choose??throw new ArgumentNullException(nameof(choose)),cancel,progress);

    static async Task<DriveStatus> StartCoreAsync(DriveRequest request,ChooseReadOnlyVolume? choose,
        CancellationToken cancel,IProgress<string>? progress,string? imageCheck=null)
    {
        cancel.ThrowIfCancellationRequested();
        request=request.Validate(false);
        LocalDrives.CheckOpening(request,imageCheck);
        if(imageCheck!=null)imageCheck=ImageWorkspaceOpen.Normalize(request,imageCheck);
        if(choose!=null)VolumeOffer.CheckRequest(request);
        if(request.Letter is char c && !DriveLetters.Free(c))throw new IOException("盘符已被占用。");
        if(MountRuntime.Version==null)throw new NotSupportedException("请先安装 WinFsp x64 和 .NET 配套组件。");
        Guid nonce=Guid.NewGuid();
        using var pipe=Listen(Startup(nonce));
        using var child=DriveProcess.Start(nonce);
        var startup=new DriveStartup(pipe,async token=>
        {
            await child.WaitForExitAsync(token).ConfigureAwait(false);
            return child.ExitCode;
        });
        using var handshake=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        handshake.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            // Only this particular child may receive paths or device information.
            var connected=pipe.WaitForConnectionAsync(handshake.Token);
            var exited=child.WaitForExitAsync(handshake.Token);
            if(await Task.WhenAny(connected,exited).ConfigureAwait(false)!=connected)
            {
                cancel.ThrowIfCancellationRequested();
                throw new IOException("后台进程未能在启动时限内连接。请核对程序目录和运行权限。");
            }
            await connected.ConfigureAwait(false);
            using var peer=Verify(pipe,child.Id);
            await handshake.CancelAsync().ConfigureAwait(false);
            using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var token=lifetime.Token;
            lifetime.CancelAfter(TimeSpan.FromHours(1));
            await Send(pipe,ImageWorkspaceOpen.Begin(nonce,request,choose!=null,imageCheck),token).ConfigureAwait(false);
            ReadOnlyVolume? selected=null;
            bool proven=request.Device==null;
            while(true)
            {
                var message=await Receive(pipe,token).ConfigureAwait(false);
                if(message.Kind=="error")throw new IOException(message.Text);
                if(message is {Kind:"volumes",Offer:{} offer,Selected:null,Status:null,Key:null,Request:null,Text:null} &&
                    message.Id==nonce && proven && choose!=null && selected==null)
                {
                    int index=await offer.ChooseAsync(request,choose,token).ConfigureAwait(false);
                    selected=offer.Get(index);
                    await Send(pipe,new("selected",offer.Ticket,Selected:index),token).ConfigureAwait(false);
                    continue;
                }
                if(message.Offer!=null || message.Selected!=null)
                    throw new InvalidDataException("收到了意外的卷选择。");
                if(message.Kind=="progress")
                {
                    if(message.Text!=null)progress?.Report(message.Text);
                    continue;
                }
                if(!proven && message is {Kind:"challenge",Key:{Length:32} key})
                {
                    try
                    {
                        var match=await Task.Run(()=>Discovery.Handoff(request.Device!,key,false,token),token)
                            .ConfigureAwait(false);
                        startup.SendingProof();
                        await Send(pipe,new("proof",nonce,Text:match.Proof),token).ConfigureAwait(false);
                    }
                    finally{CryptographicOperations.ZeroMemory(key);}
                    proven=true;
                    continue;
                }
                if(!ImageWorkspaceOpen.Confirmed(message,imageCheck,request.PreviewWithCheck,request.PreviewGeneration) ||
                    message.Status is not {} status ||
                    !proven || status.HostPid!=child.Id ||
                    choose!=null && (selected==null || !selected.Matches(status) ||
                        status.SourceKind!=(request.Device==null?"image":"device")) ||
                    status.SessionId==Guid.Empty || request.Letter.HasValue && request.Letter!=status.Letter ||
                    request.Volume.HasValue && request.Volume!=status.VolumeId ||
                    request.ExpectedContainer.HasValue && request.ExpectedContainer!=status.ContainerId ||
                    request.ExpectedVolumeXid.HasValue && request.ExpectedVolumeXid!=status.VolumeXid ||
                    request.Checkpoint.HasValue && request.Checkpoint!=status.Checkpoint ||
                    request.Partition.HasValue && request.Partition!=status.Partition ||
                    request.Snapshot!=status.Snapshot || status.ReadOnly!=(request.Workspace==null) ||
                    status.WorkspaceName!=Path.GetFileName(request.Workspace) || status.ResourceStreams!=request.ResourceStreams ||
                    status.WorkspaceSha256!=null || !request.AllowPartial && status.NeedsAttention ||
                    !LocalDrives.Ready(request,status) || !NativeVolumes.Ready(request,status) || !DeviceWorkspace.Ready(request,status))
                    throw new InvalidDataException("后台进程未确认选定的卷和挂载方式。");
                // This is the sole point of independence. Before this write a
                // manager exit always rolls back. Afterwards wait for evidence
                // even if the calling window has begun to close.
                token.ThrowIfCancellationRequested();
                using var finish=new CancellationTokenSource(TimeSpan.FromSeconds(status.DeviceWorkspace==null?12:180));
                startup.SendingCommit();
                await Send(pipe,new("commit",status.SessionId),finish.Token).ConfigureAwait(false);
                Message ready;
                try{ready=await Receive(pipe,finish.Token).ConfigureAwait(false);}
                catch(Exception ex) when(ex is IOException or OperationCanceledException)
                {
                    throw new IOException($"无法确认 {status.Letter}: 的最终挂载状态。请刷新后台盘符列表。",ex);
                }
                if(ready.Kind=="error")throw new IOException(ready.Text);
                status=ActivationResult(status,ready);
                // A lost final courtesy ACK cannot revoke a committed drive.
                await Acknowledge(pipe,ready.Id).ConfigureAwait(false);
                return request.LocalDrive?status with{LocalCapacityBytes=LocalDrives.CapacityBytes}:status;
            }
        }
        catch(Exception error)
        {
            await startup.CheckFailureAsync(error,cancel).ConfigureAwait(false);
            throw;
        }
    }

    static async Task Acknowledge(Stream pipe,Guid id)
    {
        using var end=new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try{await Send(pipe,new("ack",id),end.Token).ConfigureAwait(false);}
        catch(Exception ex) when(ex is IOException or OperationCanceledException or InvalidOperationException){}
    }

    public static async Task<IReadOnlyList<DriveStatus>> ListAsync(CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        var probes=Enumerable.Range('D','Z'-'D'+1).Select(i=>QueryAsync((char)i,cancel));
        var list=await Task.WhenAll(probes).ConfigureAwait(false);
        return list.OfType<DriveStatus>().ToArray();
    }
    public static Task<DriveStatus?> QueryAsync(char letter,CancellationToken cancel=default)=>
        ContactAsync(DriveLetters.Normalize(letter),null,cancel);

    /// <summary>Check the caller's exact session, then the Windows filesystem
    /// and serial number, before returning a root for Explorer.</summary>
    public static async Task<DriveStatus> ConfirmOpenAsync(DriveStatus expected,CancellationToken cancel=default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var current=await QueryAsync(expected.Letter,cancel).ConfigureAwait(false);
        if(current==null || !SameConnection(expected,current))
            throw new IOException("这个盘符的连接已变化。请刷新并重新选择硬盘。");
        cancel.ThrowIfCancellationRequested();
        await Task.Run(()=>
        {
            if(current.ReadOnly)DriveLetters.CheckVolume(current.Letter,current.VolumeSerialNumber,current.ResourceStreams);
            else DriveLetters.CheckWorkspace(current.Letter,current.VolumeSerialNumber);
        },cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        return current;
    }

    public static bool SameConnection(DriveStatus expected,DriveStatus current)=>
        expected.SessionId!=Guid.Empty && expected.HostPid>0 && expected.StartedUtc!=default &&
        expected.VolumeSerialNumber!=0 && expected.Letter is >='D' and <='Z' &&
        expected.StartedUtc==current.StartedUtc && expected.SourceName==current.SourceName &&
        expected.SourceKind==current.SourceKind && expected.VolumeName==current.VolumeName &&
        expected.NeedsAttention==current.NeedsAttention &&
        expected.Capacity==current.Capacity && expected.Partition==current.Partition && SameDrive(expected,current);

    public static async Task StopAsync(DriveStatus expected,CancellationToken cancel=default)
    {
        _=await DetachAsync(expected,cancel).ConfigureAwait(false);
    }

    /// <summary>仅在同一后台进程正常退出后返回卸载状态。旧版本可能没有工作区指纹。</summary>
    public static Task<DriveStatus> DetachAsync(DriveStatus expected,CancellationToken cancel=default)=>
        DetachCoreAsync(expected,cancel,null);

    static async Task<DriveStatus> DetachCoreAsync(DriveStatus expected,CancellationToken cancel,
        IProgress<NativeSaveStep>? progress)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return await ContactAsync(DriveLetters.Normalize(expected.Letter),expected,cancel,progress).ConfigureAwait(false)
            ??throw new IOException("原挂载已不在此盘符上。未卸载任何卷。");
    }

    // 旧协议严格拒绝未知 JSON 字段。利用现有可选 Text 表明调用方能接收此字段，
    // 不向旧管理器发送新字段，也不将调用方持有的旧指纹作为当前回执。
    internal const string RequestWorkspaceReceipt="workspace-sha256-v1";
    internal static Message DetachRequest(DriveStatus expected)=>new("detach",expected.SessionId,
        Status:expected with{WorkspaceSha256=null},Text:expected.ReadOnly?null:RequestWorkspaceReceipt);

    internal static bool ValidReceipt(DriveStatus status,bool detached)=>
        LocalDrives.Valid(status) && DeviceWorkspace.Valid(status,detached) && (status.WorkspaceSha256==null ||
        detached && !status.ReadOnly && !string.IsNullOrEmpty(status.WorkspaceName) &&
        status.WorkspaceGeneration>=0 && status.WorkspaceBytes>=4096 && status.WorkspaceBytes%4096==0 &&
        (status.WorkspaceGeneration==0?status.WorkspaceBytes==4096:
            status.WorkspaceGeneration<=(status.WorkspaceBytes-4096)/8192) &&
        status.WorkspaceSha256.Length==64 && status.WorkspaceSha256.All(char.IsAsciiHexDigit));

    internal static void CheckProgress(Message answer,DriveStatus? expected)
    {
        if(answer.Kind!="saving")return;
        if(expected==null && answer==new Message("saving"))throw new WorkspacePublishingException();
        throw new InvalidDataException("无效的保存进度回复。");
    }

    static async Task<DriveStatus?> ContactAsync(char letter,DriveStatus? expected,CancellationToken cancel,
        IProgress<NativeSaveStep>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        string name=Control(letter);
        if(!Exists(name))return null;
        using var pipe=Client(name);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            using var peer=Verify(pipe,expected?.HostPid);
            timeout.Token.ThrowIfCancellationRequested();
            bool device=expected?.DeviceWorkspace!=null;
            using var finish=new CancellationTokenSource(FinalWait(expected));
            var token=expected==null || device?timeout.Token:finish.Token;
            var command=expected==null?new Message("query"):DetachCommand(expected,progress!=null);
            await Send(pipe,command,token).ConfigureAwait(false);
            var answer=await ReadDetachReply(pipe,command,progress,token).ConfigureAwait(false);
            if(device && answer.Kind!="error")
            {
                expected=await SendDeviceConfirmationAsync(pipe,expected!,answer,progress,token).ConfigureAwait(false);
                // Once the exact offer is accepted, wait for the final full
                // journal readback even if the management window is closing.
                token=finish.Token;
                answer=await Receive(pipe,token).ConfigureAwait(false);
            }
            await Acknowledge(pipe,answer.Id).ConfigureAwait(false);
            CheckProgress(answer,expected);
            if(answer.Kind=="error")throw new IOException(answer.Text);
            if(answer.Status is not {} status || status.HostPid!=peer.Id || status.Letter!=letter ||
                status.SessionId!=answer.Id || status.SessionId==Guid.Empty ||
                !ValidReceipt(status,expected!=null) || !NativeVolumes.Valid(status,expected!=null) ||
                (expected==null?answer.Kind!="state":answer.Kind!="detached" || !SameDrive(expected,status)))
                throw new IOException("无法核实后台盘符身份。请刷新挂载列表。");
            if(expected!=null)
            {
                await peer.WaitForExitAsync(token).ConfigureAwait(false);
                if(peer.ExitCode!=0)throw new IOException("后台进程未正常退出。请先核对盘符和设备状态。");
            }
            return expected==null?LocalDrives.ReadInventory(status,answer.Text):status;
        }
        catch(OperationCanceledException) when(!cancel.IsCancellationRequested || expected!=null)
        {
            throw new IOException($"等待后台 {letter}: 响应超时。请刷新挂载列表。");
        }
    }

    internal static bool SameDrive(DriveStatus a,DriveStatus b)=>a.SessionId==b.SessionId && a.HostPid==b.HostPid &&
        a.Letter==b.Letter && a.VolumeSerialNumber==b.VolumeSerialNumber && a.VolumeId==b.VolumeId &&
        a.ContainerId==b.ContainerId && a.VolumeXid==b.VolumeXid && a.Checkpoint==b.Checkpoint && a.Snapshot==b.Snapshot &&
        a.ReadOnly==b.ReadOnly && a.WorkspaceName==b.WorkspaceName && a.ResourceStreams==b.ResourceStreams &&
        a.LocalDrive==b.LocalDrive && a.PublishedWorkspace==b.PublishedWorkspace && LocalPreviewOpen.Same(a,b) &&
        DeviceWorkspace.Same(a,b) && NativeVolumes.Same(a,b);
}

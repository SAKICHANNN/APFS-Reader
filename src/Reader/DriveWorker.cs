using System.Globalization;
using System.IO.Pipes;
using System.Security.Cryptography;
using Apfs.Device;
using Apfs.Mount;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Reader;

public static partial class DriveController
{
    internal static string WorkerArguments(Guid nonce,int pid,bool english)=>
        FormattableString.Invariant($"{Worker} {nonce:N} {pid}")+(english?" en":"");

    internal static (Guid Nonce,int Parent,bool English)? WorkerOptions(string[] args)
    {
        // The optional literal comes from the parent process, never from a
        // volume name. Keep the original three-argument invocation valid.
        bool english=args is [Worker,_,_,"en"];
        if(english)args=args[..3];
        if(args is not [Worker,var text,var pid] || !Guid.TryParseExact(text,"N",out var nonce) ||
            nonce==Guid.Empty || !int.TryParse(pid,NumberStyles.None,CultureInfo.InvariantCulture,out var parent) ||
            parent<=0 || parent==Environment.ProcessId)return null;
        return (nonce,parent,english);
    }

    public static async Task<int> RunWorkerAsync(string[] args)
    {
        if(WorkerOptions(args) is not {} options)return 2;
        MountRuntime.UseEnglishLabels(options.English);
        try{return await RunHost(options.Nonce,options.Parent).ConfigureAwait(false);}
        catch(Exception){return 1;} // A worker must never inherit a terminal or open an error dialog.
    }

    static async Task<int> RunHost(Guid nonce,int parent)
    {
        var volume=new HostedDrive();
        NamedPipeServerStream? control=null;
        try
        {
            // Both the startup channel and the parent process handle end here.
            // No dependency on their lifetime remains after this scope.
            using(var pipe=Client(Startup(nonce)))
            {
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
                using var manager=Verify(pipe,parent);
                bool preparingDevice=false;
                try
                {
                    var hello=await Receive(pipe,deadline.Token).ConfigureAwait(false);
                    var request=ImageWorkspaceOpen.Parse(hello,nonce,out var imageCheck);
                    bool selecting=hello.Kind=="open-current";
                    if(selecting)VolumeOffer.CheckRequest(request);
                    if(request.NativeTarget!=null)OrdinaryPeer(manager);
                    char letter=request.Letter??DriveLetters.Choose();
                    if(!DriveLetters.Free(letter))throw new IOException("盘符已被占用。");
                    Target? device=null;
                    if(request.Device!=null)
                    {
                        preparingDevice=true;
                        device=await ProveDevice(pipe,request.Device,nonce).ConfigureAwait(false);
                    }
                    using var preparation=new CancellationTokenSource(TimeSpan.FromHours(1));
                    using var listening=CancellationTokenSource.CreateLinkedTokenSource(preparation.Token);
                    var pending=WatchCommit(pipe,preparation,listening.Token);
                    try
                    {
                        Task Progress(string text)=>Send(pipe,new("progress",Text:text),preparation.Token);
                        async Task<int> Pick(VolumeOffer offer)
                        {
                            await Send(pipe,new("volumes",nonce,Offer:offer),preparation.Token).ConfigureAwait(false);
                            int index=offer.Reply(await pending.ConfigureAwait(false));
                            pending=WatchCommit(pipe,preparation,listening.Token);
                            return index;
                        }
                        await volume.Prepare(request,letter,device,Progress,preparation.Token,selecting?Pick:null,imageCheck)
                            .ConfigureAwait(false);
                        var state=volume.Current();
                        control=Listen(Control(letter));
                        preparation.CancelAfter(TimeSpan.FromSeconds(state.DeviceWorkspace==null?15:185));
                        await Send(pipe,new("prepared",state.SessionId,Status:state,Text:volume.OpeningImageDigest),
                            preparation.Token).ConfigureAwait(false);
                        var decision=await pending.ConfigureAwait(false);
                        if(decision.Kind!="commit" || decision.Id!=state.SessionId ||
                            decision.Offer!=null || decision.Selected!=null)
                            throw new InvalidDataException("后台盘符没有收到本次挂载的确认。");
                        preparingDevice=false;
                        volume.Current();
                        volume.Activate(preparation.Token);
                        var active=state.DeviceWorkspace==null?null:volume.Current();
                        if(active!=null)_=ActivationResult(state,new("ready",state.SessionId,Status:active));
                        await NotifyActivated(pipe,state.SessionId,preparation.Token,active).ConfigureAwait(false);
                    }
                    finally
                    {
                        await listening.CancelAsync().ConfigureAwait(false);
                        try{await pending.ConfigureAwait(false);}catch(Exception){ }
                    }
                }
                catch(Exception error)
                {
                    string message=Display.Error(error);
                    int code=1;
                    try{code=await CloseStartupAsync(volume,preparingDevice,error).ConfigureAwait(false);}
                    catch(Exception ex){message+="\n"+Display.Error(ex);}
                    await ErrorResponse(pipe,message).ConfigureAwait(false);
                    return code;
                }
            }
            return await ControlLoop(control,volume).ConfigureAwait(false);
        }
        finally
        {
            control?.Dispose();
            await volume.CloseAsync().ConfigureAwait(false);
        }
    }

    internal static async Task<int> CloseStartupAsync(HostedDrive volume,bool preparingDevice,Exception error)
    {
        await volume.CloseAsync(error).ConfigureAwait(false);
        if(!preparingDevice)return 1;
        return DriveStartup.ClosedCode(volume.PhysicalOpenStarted,volume.StartupHelperExit??Session.GetHelperExit(error));
    }

    static async Task<Target> ProveDevice(PipeStream pipe,Target request,Guid nonce)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var key=RandomNumberGenerator.GetBytes(32);
        try
        {
            await Send(pipe,new("challenge",nonce,Key:key),limit.Token).ConfigureAwait(false);
            var selected=Discovery.Handoff(request,key,true,limit.Token);
            var reply=await Receive(pipe,limit.Token).ConfigureAwait(false);
            if(reply is not {Kind:"proof",Text:{Length:64} proof} || reply.Id!=nonce ||
                !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(proof),Convert.FromHexString(selected.Proof)))
                throw new IOException("两个进程识别的硬件不同。为保护数据，已停止挂载。");
            return selected.Selected;
        }
        finally{CryptographicOperations.ZeroMemory(key);}
    }

    // A closed manager must cancel an in-flight catalog read, even during a
    // lengthy scan. WinFsp accepts no independent host until a fresh commit.
    static async Task<Message> WatchCommit(PipeStream pipe,CancellationTokenSource work,CancellationToken cancel)
    {
        try{return await Receive(pipe,cancel).ConfigureAwait(false);}
        catch {await work.CancelAsync().ConfigureAwait(false);throw;}
    }

    static async Task<int> ControlLoop(NamedPipeServerStream control,HostedDrive volume)
    {
        while(!volume.Stopping.IsCompleted)
        {
            using var waiting=new CancellationTokenSource();
            var connect=control.WaitForConnectionAsync(waiting.Token);
            if(await Task.WhenAny(connect,volume.Stopping).ConfigureAwait(false)!=connect)
            {
                await waiting.CancelAsync().ConfigureAwait(false);
                try{await connect.ConfigureAwait(false);}catch(OperationCanceledException){}
                break;
            }
            try{await connect.ConfigureAwait(false);}
            catch(IOException) when(!control.IsConnected){continue;}
            bool detaching=false;
            Guid? refusal=null;
            try
            {
                using var peer=Verify(control);
                using var requestTime=new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var command=await Receive(control,requestTime.Token).ConfigureAwait(false);
                DriveStatus status;
                bool query=command==new Message("query");
                try{status=volume.Current(query);}
                catch(WorkspacePublishingException) when(query)
                {
                    // A progress indication contains no identity, status or receipt.
                    // Never return it in place of an explicit detach result.
                    await Send(control,new("saving"),requestTime.Token).ConfigureAwait(false);
                    await AwaitAck(control,Guid.Empty).ConfigureAwait(false);
                    continue;
                }
                DriveSave? save=null;
                if(command.Kind==SavePrepare)
                {
                    OrdinaryPeer(peer);
                    refusal=status.SessionId;
                    var offer=SaveOffer(command,status);
                    save=volume.PrepareSave(status);
                    if(status.LocalDrive)
                        offer=offer with{Text=LocalExportSize.Encode(volume.LocalExport(status,requestTime.Token))};
                    await Send(control,offer,requestTime.Token).ConfigureAwait(false);
                    var decision=await Receive(control,requestTime.Token).ConfigureAwait(false);
                    ConfirmSave(decision,status.SessionId);
                    // A subsequent failure of the host or its identity checks
                    // is not proof that the workspace is still available.
                    refusal=null;
                    var latest=volume.Current();
                    MatchSave(status,latest);
                    if(!LocalDrives.SameRevision(status,latest))
                    {
                        if(!volume.Stopping.IsCompleted)refusal=status.SessionId;
                        throw new IOException("The drive changed during the space check. Refresh it and try again.");
                    }
                    status=latest;
                    volume.PrepareSave(status);
                    if(peer.HasExited)throw new IOException("交接客户端已退出。");
                }
                var previous=status;
                if(save!=null || command.Kind=="detach")
                {
                    if(command.Id!=status.SessionId || command.Status==null ||
                        !NativeVolumes.Valid(command.Status,false) || !SameDrive(command.Status,status))
                        throw new IOException("该挂载已变化。未执行卸载。");
                    bool updates=save==null && WantsNativeSteps(command,status);
                    if(updates)
                    {
                        using var noticeTime=new CancellationTokenSource(TimeSpan.FromSeconds(4));
                        await Send(control,CheckingFiles(status.SessionId),noticeTime.Token).ConfigureAwait(false);
                    }
                    if(status.DeviceWorkspace!=null)
                    {
                        var offer=DeviceReleaseOffer(command,status);
                        await Send(control,offer,requestTime.Token).ConfigureAwait(false);
                        var confirmation=await Receive(control,requestTime.Token).ConfigureAwait(false);
                        ConfirmDeviceRelease(offer,confirmation,requestTime.Token);
                        if(peer.HasExited)throw new IOException("管理客户端已退出，未开始卸载。");
                    }
                    long? generation=save!=null && status.LocalDrive?status.WorkspaceGeneration:null;
                    if(!volume.TryDrain(status.DeviceWorkspace==null?default:requestTime.Token,generation))
                    {
                        if(save!=null && !volume.Stopping.IsCompleted)refusal=status.SessionId;
                        if(generation!=null)throw new IOException("Files changed or are still open. Close them and try again.");
                        throw new IOException("仍有文件正在读取或尚未关闭。请先结束复制并关闭这些文件，再重试卸载。");
                    }
                    detaching=true;
                    if(updates)await NotifyVerifyingAsync(control,status.SessionId).ConfigureAwait(false);
                    status=await volume.FinishDetachAsync(status,save!=null || updates || command.Text==RequestWorkspaceReceipt)
                        .ConfigureAwait(false);
                }
                else if(command.Kind!="query")throw new InvalidDataException("不支持此盘符管理操作。");
                using var responseTime=new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var answer=save!=null?SaveAnswer(previous,status,save):
                    new Message(detaching?"detached":"state",status.SessionId,Status:status,
                        Text:query?LocalDrives.Inventory(status):null);
                await Send(control,answer,responseTime.Token).ConfigureAwait(false);
                await AwaitAck(control,status.SessionId).ConfigureAwait(false);
                if(detaching)return 0;
            }
            catch(Exception ex)
            {
                await ErrorResponse(control,Display.Error(ex),detaching?null:refusal).ConfigureAwait(false);
                if(detaching)return 1;
            }
            finally
            {
                // A broken client makes IsConnected false but the server handle
                // still needs DisconnectNamedPipe before the next listen.
                try{control.Disconnect();}catch(IOException){}catch(InvalidOperationException){}
            }
        }
        return 3;
    }

    // Only after both a validated commit and successful activation. From
    // this point the independent control pipe owns the live drive. A manager
    // closing during notification must never tear it down under applications.
    internal static async Task NotifyActivated(Stream pipe,Guid id,CancellationToken token,DriveStatus? active=null)
    {
        try{await Send(pipe,new("ready",id,Status:active),token).ConfigureAwait(false);}
        catch(Exception ex) when(ex is IOException or OperationCanceledException or InvalidOperationException){return;}
        await AwaitAck(pipe,id).ConfigureAwait(false);
    }

    static async Task AwaitAck(Stream pipe,Guid id)
    {
        using var end=new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var ack=await Receive(pipe,end.Token).ConfigureAwait(false);
            if(ack.Kind!="ack" || ack.Id!=id)return;
        }
        catch(Exception){ /* Connection loss after the request was handled. */ }
    }

    static async Task ErrorResponse(PipeStream pipe,string text,Guid? refusal=null)
    {
        using var end=new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var id=refusal??Guid.Empty;
            await Send(pipe,new(refusal.HasValue?SaveRefused:"error",id,Text:text),end.Token).ConfigureAwait(false);
            await AwaitAck(pipe,id).ConfigureAwait(false);
        }
        catch(Exception){ /* No recipient left. */ }
    }
}

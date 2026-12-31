using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

// A host always has sole ownership of the file system(s) it takes down. There
// is no dismount-by-letter fallback, even if the mapping changes under us.
internal sealed class HostedDrive
{
    Session? session;
    MountedVolumes? drives;
    WorkspaceFileGuard? pin;
    WorkspaceLog? log;
    WorkspaceMount? workspace;
    DeviceJournal? deviceJournal;
    DriveSave? save;
    WritableImage? native;
    ReopenSource? historyLease;
    ReopenSource.ChunkContinuation? chunkHistory;
    DriveStatus? initial;
    bool closed,drained;
    internal bool PhysicalOpenStarted {get;private set;}
    internal string? OpeningImageDigest {get;private set;}
    internal Task<HelperExitStatus>? StartupHelperExit=>session?.HelperExit;

    internal Task Stopping=>workspace?.Stopping??drives!.Current.StopRequested;
    internal bool TryDrain(CancellationToken cancel=default,long? generation=null)=>!closed && !drained &&
        (drained=workspace!=null?workspace.TryDrain(cancel,generation):generation==null && drives!.Counters.TryDrain());
    internal void Activate(CancellationToken cancel=default)
    {
        deviceJournal?.Revalidate(cancel);
        cancel.ThrowIfCancellationRequested();
        workspace?.Activate();
        if(deviceJournal!=null && (session?.Failed!=false || workspace==null || workspace.Stopping.IsCompleted))
            throw new IOException("工作区未能接入，来源状态已经变化。");
    }
    internal DriveSave PrepareSave(DriveStatus status)
    {
        if(closed || drained || save==null || workspace==null || pin==null || session==null ||
            workspace.Letter!=status.Letter || workspace.Serial!=status.VolumeSerialNumber ||
            workspace.Stopping.IsCompleted || !ReferenceEquals(log,workspace.Tree.CommittedLog))
            throw new IOException("该后台挂载不是可交接的本地镜像工作区。");
        save.CheckSource(status,session,workspace.Tree,pin);
        return save;
    }
    internal SparseExport LocalExport(DriveStatus status,CancellationToken cancel)
    {
        if(!status.LocalDrive || !LocalDrives.Valid(status) || closed || drained || workspace==null ||
            initial?.SessionId!=status.SessionId || workspace.Serial!=status.VolumeSerialNumber ||
            workspace.Stopping.IsCompleted || save==null || !ReferenceEquals(log,workspace.Tree.CommittedLog))
            throw new IOException("This local drive is unavailable.");
        SparseExport? plan=null;
        workspace.ReadState(()=>plan=Images.FreshWorkspace.MeasureLocal(workspace.Tree,
            status.WorkspaceGeneration,status.WorkspaceBytes,cancel));
        return plan!;
    }

    internal DriveStatus Current(bool query=false)
    {
        if(workspace!=null)
        {
            DriveStatus? status=null;
            workspace.ReadState(()=>
            {
                var now=LocalDrives.Sample(initial!,workspace.Counters,log!,workspace.Tree);
                status=native==null?now:NativeVolumes.Describe(now,native,workspace.Tree,false);
            },query);
            return status!;
        }
        drives!.Check();
        return initial!.Sample(drives.Counters);
    }

    internal async Task Prepare(DriveRequest request,char letter,Target? liveDevice,
        Func<string,Task> report,CancellationToken cancel,Func<VolumeOffer,Task<int>>? pick=null,
        string? imageCheck=null)
    {
        LocalDrives.CheckOpening(request,imageCheck);
        if(imageCheck!=null)imageCheck=ImageWorkspaceOpen.Normalize(request,imageCheck);
        await report(liveDevice==null?"正在打开只读来源…":"请在 Windows 提示时确认只读访问设备。").ConfigureAwait(false);
        if((request.Device!=null)!=(liveDevice!=null) || liveDevice!=null &&
            !DeviceJournal.Matches(request.Device!,liveDevice))
            throw new IOException("工作进程没有核实本次选择的设备。");
        if(liveDevice!=null)
        {
            cancel.ThrowIfCancellationRequested();
            PhysicalOpenStarted=true;
        }
        if(request.Previous is {PreserveHistory:true} history)
        {
            // Verify the retained digest before the general session parser
            // sees this file. Keep this same read-only handle through commit.
            request=request.Validate(true);
            await report("正在核对独立保存的摘要，锁定上一版镜像…").ConfigureAwait(false);
            historyLease=ReopenSource.Open(history.Image,history.Expected,cancel);
        }
        if(request.PreviewWithCheck!=null)
            await report(LocalPreviewOpen.Checking).ConfigureAwait(false);
        var opened=request.PreviewWithCheck!=null?
            await LocalDrives.OpenPreviewAsync(request.Images.Single(),imageCheck,report,cancel,
                request.PreviewGeneration).ConfigureAwait(false):
            liveDevice!=null?await Session.PhysicalAsync(liveDevice,cancel).ConfigureAwait(false):
            request.Demo?Session.Demo(cancel):request.Images.Length>1?Session.SegmentedImage(request.Images,cancel):
                Session.Image(request.Images.Single(),cancel);
        await PrepareOpened(request,letter,opened,()=>Discovery.Inspect(),report,cancel,pick,imageCheck).ConfigureAwait(false);
    }

    // Ownership is transferred before the first cancellable step. The production
    // worker always supplies its own discovery function, never one from the client.
    internal async Task PrepareOpened(DriveRequest request,char letter,Session opened,Func<DiscoveryReport> inventory,
        Func<string,Task> report,CancellationToken cancel,Func<VolumeOffer,Task<int>>? pick=null,
        string? imageCheck=null)
    {
        if(closed || session!=null)throw new InvalidOperationException("后台会话已使用。");
        session=opened;
        request=request.Validate(true);
        LocalDrives.CheckOpening(request,imageCheck);
        if(imageCheck!=null)
        {
            if(pick!=null)throw new ArgumentException("Unexpected read-only volume selection.");
            imageCheck=ImageWorkspaceOpen.Normalize(request,imageCheck);
        }
        LocalPreviewOpen.CheckSource(request,opened,imageCheck,pick!=null);
        if(request.PreviewWithCheck!=null)OpeningImageDigest=opened.LocalPreviewDigest;
        var liveDevice=opened.Device;
        if((request.Device!=null)!=(liveDevice!=null) || liveDevice!=null &&
            !DeviceJournal.Matches(request.Device!,liveDevice) || request.Letter is {} requested && requested!=letter)
            throw new IOException("设备或盘符与已核对的挂载请求不一致。");
        IndexedPartition? indexed=null;
        if(request.PartitionIndex is {} pathToIndex)
        {
            await report("正在核对分区索引和当前设备。源盘保持只读，改动只存到本地工作区…").ConfigureAwait(false);
            // The session owns a restored index, even if the final progress
            // report fails before this method can start the journal.
            await NativeVolumes.DuringPreparation(report,cancel,(meter,token)=>
                indexed=session.RestorePartitionIndex(request.Volume!.Value,pathToIndex,request.ExpectedIndex!,
                    inventory,token,meter.DeviceIndex())).ConfigureAwait(false);
        }
        await report("正在核对 APFS 检查点和卷身份…").ConfigureAwait(false);
        ReadOnlyVolume? expected=null;
        if(pick!=null)
        {
            var offer=VolumeOffer.Discover(request,session,cancel);
            int answer=await pick(offer).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            expected=offer.Get(answer);
            request=offer.Bind(request,answer);
            if(!DriveLetters.Free(letter))throw new IOException("刚才的盘符已被占用，请重新打开。");
        }
        var (index,view,chosen)=request.SelectVolume(session,cancel);
        if(expected!=null)
        {
            VolumeOffer.CheckCurrent(view);
            if(ReadOnlyVolume.From(index,view,chosen)!=expected)
                throw new IOException("选择期间硬盘内容发生了变化，请重新打开。");
        }
        Snapshot? snap=null;
        if(request.Snapshot is ulong sx)
            snap=view.Selection.GetSnapshots(chosen,cancel).SingleOrDefault(s=>s.Xid==sx)
                ??throw new ArgumentException("所选卷的快照已不存在。");
        await report("正在读取目录和文件位置…").ConfigureAwait(false);
        var catalog=session.Read(chosen,snap,cancel);
        if(request.ExpectedVolumeXid.HasValue && request.ExpectedVolumeXid!=catalog.Volume.Xid)
            throw new IOException("所选卷的版本已变化，请重新选择。");
        if(request.CheckSpace)
        {
            await report("正在核对空间分配记录…").ConfigureAwait(false);
            if(indexed!=null && catalog.Space?.Plan.CanTryWithinBudget==true)session.CheckSpaceWithinBudget(cancel);
            else session.CheckSpace(cancel);
        }
        ReopenSource.Continuation? continuation=null;
        string warning=request.PreviewWithCheck==false?LocalPreviewOpen.Unverified:Display.Risk(catalog,false);
        if(opened.LocalPreviewGeneration is long step)
            warning=(LocalPreviewOpen.EarlierNotice(step)+"\n"+warning).TrimEnd();
        if(session.SparseInfo is {Directory:true,ZeroBytes:>0})
            warning=("稀疏包按格式填零，无法排除缺少分片。\n"+warning).TrimEnd();
        if(catalog.NeedsAttention && !request.AllowPartial)
            throw new InvalidOperationException("索引或版本存在风险，请核对警告后再决定是否挂载。\n"+warning);
        cancel.ThrowIfCancellationRequested();
        if(request.NativeExistingBytes!=null)
        {
            if(pick!=null || imageCheck!=null || indexed!=null || liveDevice!=null)
                throw new InvalidDataException("Unexpected selection for an editable APFS copy.");
            await report("正在核对原件并准备独立的 APFS 副本…").ConfigureAwait(false);
            WorkspaceTree? prepared=null;
            await NativeVolumes.DuringPreparation(report,cancel,(meter,token)=>
            {
                (pin,log,prepared,native)=NativeVolumes.PrepareExisting(request,session,token,meter.Source(false));
            }).ConfigureAwait(false);
            if(prepared==null || native is not ExistingActiveImage copy || copy.SourceSha256!=request.NativeBaseSha256)
                throw new InvalidDataException("The private APFS copy could not be verified.");
            await report($"正在将 APFS 副本接入 Windows {letter}: …").ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            workspace=WorkspaceMount.Start(prepared,letter,pending:true,publish:copy.Flush);
        }
        else if(request.Workspace is string destination)
        {
            if(indexed!=null)
            {
                await report(request.CreateWorkspace?"正在核对当前卷及独立目标盘，新建本地工作区…":
                    "正在核对当前卷、独立目标盘及上次的工作区摘要…").ConfigureAwait(false);
                deviceJournal=await DeviceJournal.OpenAsync(session,indexed,request,report,cancel).ConfigureAwait(false);
                pin=deviceJournal.Pin;
                log=deviceJournal.Log;
            }
            else
            {
                if(liveDevice!=null)throw new IOException("物理分区缺少已核对的索引。");
                await report("正在核对完整原镜像和卷目录，首次打开较大的镜像可能需要等待…").ConfigureAwait(false);
                string identity;
                if(request.NativeTarget!=null)
                {
                    string? checkedSource=null;
                    await NativeVolumes.DuringPreparation(report,cancel,(meter,token)=>
                        checkedSource=session.WorkspaceIdentity(token,meter.Source(false))).ConfigureAwait(false);
                    identity=checkedSource??throw new InvalidDataException("未完成来源核对。");
                }
                else identity=session.WorkspaceIdentity(cancel);
                if(request.NativeTarget is {} target)
                {
                    if(!string.Equals(request.NativeBaseSha256,session.ImageCheck!.StoredSha256,
                        StringComparison.OrdinalIgnoreCase))
                        throw new IOException("来源镜像的内容已改变。");
                    if(request.Previous is {PreserveHistory:true} priorVersion)
                    {
                        if(historyLease==null || priorVersion.Expected.Label!=catalog.Volume.Name ||
                            priorVersion.Expected.Bytes!=catalog.Capacity)
                            throw new InvalidDataException("来源镜像或保留的历史版本不一致。");
                        await report("正在验证卷标识、历史分配记录和检查点…").ConfigureAwait(false);
                        if(ChunkActiveImage.Supports(catalog.Capacity))
                            chunkHistory=historyLease.PrepareChunks(priorVersion.HistoryKey,cancel);
                        else
                            continuation=priorVersion.HistoryKey is {} key?
                                historyLease.PrepareAnchoredContinuation(key,cancel):historyLease.PrepareContinuation(cancel);
                    }
                    else
                    {
                        int mib=0;
                        if(ChunkActiveImage.Supports(catalog.Capacity))
                        {
                            await NativeVolumes.DuringPreparation(report,cancel,(meter,token)=>
                                mib=ChunkActiveImage.Blank(session,token,
                                    meter.Track(NativePreparationStep.CheckingLayout)).Layout.MiB).ConfigureAwait(false);
                        }
                        else mib=ActiveImage.Blank(session).MiB;
                        if(catalog.Capacity!=((long)mib<<20))
                            throw new InvalidDataException("磁盘分区与底本大小不一致。");
                    }
                    NativeVolumes.PreviewPreparation(target,destination,catalog.Capacity,request.NativeDisk);
                }
                cancel.ThrowIfCancellationRequested();
                await report(request.CreateWorkspace?"正在新建本地工作区…":"正在核对已有工作区与来源是否匹配…")
                    .ConfigureAwait(false);
                if(request.Previous is {PreserveHistory:false} prior)
                {
                    if(request.NativeTarget==null || !request.CreateWorkspace)
                        throw new InvalidDataException("继续编辑需要独立的新卷和新的工作区。");
                    await report("正在核对上一版镜像，复制并复读普通文件和目录…").ConfigureAwait(false);
                    using var selected=ReopenSource.Open(prior.Image,prior.Expected,cancel);
                    cancel.ThrowIfCancellationRequested();
                    NativeVolumes.PreviewPreparation(request.NativeTarget,destination,catalog.Capacity,request.NativeDisk);
                    pin=WorkspaceFileGuard.Open(destination,true);
                    log=new WorkspaceLog(pin.Stream,identity,true,cancel);
                    var imported=selected.ImportInto(session,pin,log,cancel);
                    if(imported.SourceId!=identity || imported.Generation!=1 || imported.Bytes!=log.FileBytes ||
                        imported.Sha256!=log.Fingerprint || log.RecoveredTailBytes!=0)
                        throw new InvalidDataException("导入回执与本次工作区不一致，已停止挂载。");
                }
                else
                {
                    pin=WorkspaceFileGuard.Open(destination,request.CreateWorkspace);
                    log=new WorkspaceLog(pin.Stream,identity,request.CreateWorkspace,cancel);
                }
            }
            var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes,cancel,
                imageAttributes:session.Device==null && session.ImageCheck!=null &&
                    request.Images.Length==1 && request.NativeTarget==null);
            if(tree.FreeBytes==0)throw new IOException("本地可用空间不足，请先释放空间再打开改动文件。");
            cancel.ThrowIfCancellationRequested();
            if(log.RecoveredTailBytes>0)
                warning=$"有 {Display.Size(log.RecoveredTailBytes)} 未完成记录。已打开上次完整提交。\n"+warning;
            if(deviceJournal==null)
            {
                await report(imageCheck==null?"正在读取完整工作区日志，建立卸载时用于比对的 SHA-256 指纹…":
                    MountRuntime.EnglishLabels?"Checking your edits against the last saved version…":
                    "正在核对工作区是否与上次保存的版本一致…").ConfigureAwait(false);
                if(request.LocalDrive)
                    await NativeVolumes.DuringPreparation(report,cancel,(meter,token)=>
                        OpeningImageDigest=ImageWorkspaceOpen.Observe(log,imageCheck,token,
                            meter.Track(NativePreparationStep.CheckingEdits))).ConfigureAwait(false);
                else OpeningImageDigest=ImageWorkspaceOpen.Observe(log,imageCheck,cancel);
                if(request.LocalDrive)LocalDrives.Bind(request,session,tree,OpeningImageDigest,cancel);
            }
            if(request.NativeTarget is {} path)
            {
                await report(continuation==null && chunkHistory==null?"正在准备独立的 APFS 新卷并回读检查点…":
                    "正在复制已核对的原件，并逐字节复核新文件…").ConfigureAwait(false);
                if(chunkHistory!=null || continuation==null && ChunkActiveImage.Supports(catalog.Capacity))
                {
                    await NativeVolumes.DuringPreparation(report,cancel,(meter,token)=>
                        native=chunkHistory!=null?new ChunkActiveImage(path,session,tree,pin,chunkHistory,token,meter):
                            new ChunkActiveImage(path,session,tree,pin,token,request.NativeDisk,meter))
                        .ConfigureAwait(false);
                }
                else native=continuation!=null?new ActiveImage(path,session,tree,pin,continuation,cancel):
                    new ActiveImage(path,session,tree,pin,cancel,request.NativeDisk);
            }
            else if(request.Images is [string image])save=new(image,destination,log.SourceIdentity);
            cancel.ThrowIfCancellationRequested();
            await report($"正在将本地工作区接入 Windows {letter}: …").ConfigureAwait(false);
            deviceJournal?.Revalidate(cancel);
            workspace=WorkspaceMount.Start(tree,letter,pending:true,publish:native==null?null:native.Flush);
        }
        else
        {
            await report($"正在接入 Windows {letter}: …").ConfigureAwait(false);
            drives=session.Attach(letter,request.AllowPartial,request.ResourceStreams);
        }
        var kind=request.PreviewWithCheck!=null?LocalPreviewOpen.Kind(request):
            liveDevice!=null?"device":request.Demo?"demo":request.Images.Length>1?"segments":"image";
        initial=new()
        {
            SessionId=Guid.NewGuid(),HostPid=Environment.ProcessId,Letter=letter,StartedUtc=DateTimeOffset.UtcNow,
            LocalPreviewGeneration=opened.LocalPreviewGeneration,
            SourceKind=kind,SourceName=liveDevice?.ToString()??(request.Demo?"示例卷":
                Path.GetFileName(Path.TrimEndingDirectorySeparator(request.Images[0]))),
            ContainerId=view.Container.Uuid,Capacity=view.Container.Capacity,FreeBytes=catalog.ExplorerFreeBytes,
            VolumeId=chosen.Uuid,VolumeName=catalog.Volume.Name,VolumeXid=catalog.Volume.Xid,
            Partition=index+1,Checkpoint=view.Selection.Checkpoint.Xid,Snapshot=snap?.Xid,
            ReadOnly=workspace==null,WorkspaceName=Path.GetFileName(request.Workspace),LocalDrive=request.LocalDrive,
            DeviceWorkspace=deviceJournal?.Proof,RecoveredTailBytes=log?.RecoveredTailBytes??0,
            VolumeSerialNumber=workspace?.Serial??drives!.Current.Serial,ResourceStreams=drives?.ResourceStreams??false,
            NeedsAttention=catalog.NeedsAttention,Warning=warning,
            PublishedWorkspace=save!=null && ReopenSource.PublicationProfile(session),
            NativePreviousSha256=request.Previous?.Expected.Sha256,
            NativeHistoryStartXid=continuation?.Predecessor.Generation??chunkHistory?.Receipt.Xid
        };
        if(deviceJournal!=null)
        {
            // Freeze the true starting commit and size before activation. A
            // generation-zero workspace already includes a 4 KiB header.
            initial=Current();
            if(!DeviceWorkspace.Ready(request,initial))
                throw new IOException("设备工作区初始状态与挂载请求不符。");
        }
        cancel.ThrowIfCancellationRequested();
    }

    internal Task CloseAsync(Exception? startupFailure=null)=>CloseCoreAsync(startupFailure,null,false);

    internal async Task<DriveStatus> FinishDetachAsync(DriveStatus status,bool receipt)
    {
        if(!drained || initial?.SessionId!=status.SessionId)
            throw new IOException("未能确认本次挂载已排空。");
        return await CloseCoreAsync(null,status,receipt).ConfigureAwait(false)
            ??throw new IOException("该挂载已经关闭，无法确认最终状态。");
    }

    async Task<DriveStatus?> CloseCoreAsync(Exception? startupFailure,DriveStatus? status,bool receipt)
    {
        if(closed)return null;
        closed=true;
        var helper=session?.HelperExit??(startupFailure==null?null:Session.GetHelperExit(startupFailure));
        Exception? error=null;
        void ConfirmSource(WorkspaceMount ended)
        {
            // The log itself reports Faulted after normal disposal. Only
            // sample the still-live catalog, dispatcher and source here.
            if(ended.Failure!=null || ended.Counters.Errors!=0 ||
                ended.Counters.Activity is not {OpenReadHandles:0,ActiveReads:0} ||
                ended.Tree.Catalog.Faulted || session?.Failed!=false ||
                !ReferenceEquals(ended.Tree.Catalog,session.Catalog))
                throw new IOException("来源或工作区在卸载期间失效，无法确认本次保存。请保留原件和日志。");
        }
        foreach(IDisposable? owned in new IDisposable?[]{workspace,native,chunkHistory,log,pin,session,historyLease})
        {
            if(status!=null && owned is Session && workspace!=null)
            {
                // Last point before deliberately closing the source lease.
                // A failed check must never skip release of that lease.
                try{ConfirmSource(workspace);}
                catch(Exception ex){error??=ex;}
            }
            try
            {
                owned?.Dispose();
                if(status!=null && owned is Session {InterruptedBeforeClose:true})
                    throw new IOException("只读助手在关闭通道前中断或状态不明，无法确认本次卸载。");
                // 成功排空后不再调用 Current/Settle。先让主机停止所有回调，再在
                // 仍独占日志及父目录期间取值。任何后续关闭失败都不交付此回执。
                if(status!=null && owned is WorkspaceMount ended)
                {
                    ConfirmSource(ended);
                    if(ended.Tree.Failed || log==null || !ReferenceEquals(ended.Tree.CommittedLog,log) ||
                        pin==null || !log.Owns(pin.Stream))
                        throw new IOException("工作区关闭时来源或日志状态异常，无法确认最终状态。");
                    var beforeDrain=status;
                    status=status.SampleWorkspace(ended.Counters,log,
                        status.LocalDrive?LocalDrives.Remaining(ended.Tree):ended.Tree.ReportedFreeBytes,
                        receipt || native!=null || deviceJournal!=null);
                    if(deviceJournal!=null)
                    {
                        if(!receipt || native!=null || initial==null || !DriveController.SameDrive(initial,beforeDrain))
                            throw new IOException("设备工作区需要单独核对本次卸载的回执。");
                        deviceJournal.VerifyFinal(beforeDrain,status);
                    }
                    ConfirmSource(ended);
                    if(ended.Tree.Failed || status.Errors!=0)
                        throw new IOException("取样时工作区读写出现错误，不能交付保存回执。");
                    if(native!=null)
                    {
                        // No callbacks remain. Validate the final status before the
                        // non-replacing rename, and return it only after success.
                        status=NativeVolumes.Describe(status,native,ended.Tree,true);
                        if(!DriveController.ValidReceipt(status,true) || ended.Counters.Errors!=0)
                            throw new IOException("安全卸载未通过最终核对，请保留底本和工作区。");
                        ConfirmSource(ended);
                        native.Commit();
                    }
                }
            }
            catch(Exception ex){error??=ex;}
        }
        if(helper!=null)
        {
            bool confirmed=false;
            try{confirmed=await helper.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false)==HelperExitStatus.Confirmed;}
            catch(Exception){ /* A timeout or a fault is not an exit receipt. */ }
            if(!confirmed)throw new IOException("无法确认只读助手已退出。请等待 Windows 确认可以安全移除设备。",error);
        }
        if(error!=null)throw new IOException("未能完成后台挂载的关闭检查。"+Display.Error(error),error);
        // A short read can start and finish after the worker's last query but
        // before TryDrain seals admission. Take the final read-only sample once
        // the Windows dispatcher and the source have both finished closing.
        if(status!=null && drives!=null && workspace==null)status=status.Sample(drives.Counters);
        return status;
    }
}

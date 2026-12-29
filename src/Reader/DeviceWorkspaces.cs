using Apfs.Core;
using Apfs.Device;
using System.Runtime.ExceptionServices;

namespace Apfs.Reader;

/// <summary>Only a current, readable volume can be offered. Its directory and
/// allocation records still need verification at attachment or recovery.</summary>
public sealed record DeviceVolume(Guid PartitionId,Guid ContainerId,ulong Checkpoint,
    Guid VolumeId,ulong VolumeXid,string Name)
{
    // Descriptive counts from the volume header. Never selectors or proof of identity.
    public ulong? Files {get;init;}
    public ulong? Folders {get;init;}

    /// <summary>Pin the complete current selection. Session.Inspect cannot use a
    /// checkpoint different from the one authenticated by the partition index.</summary>
    public DriveRequest Attach(Target target,char letter,string partitionIndex,string expectedIndex,
        string workspace,bool create,string? expectedWorkspace=null)
    {
        Check(target,VolumeId);
        return new DriveRequest
        {
            Device=target,Letter=letter,Volume=VolumeId,ExpectedContainer=ContainerId,Checkpoint=Checkpoint,
            ExpectedVolumeXid=VolumeXid,PartitionIndex=partitionIndex,ExpectedIndex=expectedIndex,Workspace=workspace,
            CreateWorkspace=create,ExpectedWorkspace=expectedWorkspace,CheckSpace=true
        }.Validate(false);
    }

    internal void Check(Target target,Guid volume)
    {
        if(PartitionId!=target.PartitionId || ContainerId==Guid.Empty || volume==Guid.Empty ||
            volume!=VolumeId || Checkpoint==0 || VolumeXid==0 || VolumeXid>Checkpoint)
            throw new ArgumentException("卷与所选分区或版本不符，请重新读取卷列表。");
    }

    internal void Check(PhysicalSourceBinding binding)
    {
        Check(binding.Selected,binding.VolumeId);
        if(binding.ContainerId!=ContainerId || binding.CheckpointXid!=Checkpoint || binding.VolumeXid!=VolumeXid)
            throw new IOException("设备上的容器、检查点或卷版本已改变，请重新读取卷列表。");
    }
}

/// <summary>Both review and copy require an independently saved index digest.
/// A copy additionally requires the digest of the entire log, including its tail.</summary>
public sealed record DeviceRecoveryRequest(Guid Volume,string PartitionIndex,string ExpectedIndex,
    string Workspace,string? Destination=null,string? ExpectedWorkspace=null)
{
    public void Validate(bool publish)
    {
        Session.ValidatePartitionIndexRequest(Volume,PartitionIndex);
        IndexedPartition.ValidatePin(ExpectedIndex);
        if(publish && string.IsNullOrWhiteSpace(Destination))
            throw new ArgumentException("另存已核对的提交时需要指定新的 .apfswork 文件。");
        try{DeviceRecovery.CheckRequest(Workspace,Destination,ExpectedWorkspace,publish);}
        catch(IOException error){throw new ArgumentException(error.Message,error);}
        if(ExpectedIndex.Equals(ExpectedWorkspace,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("请分别使用索引摘要和预览时取得的原工作区完整摘要。");
    }
}

/// <summary>Explicit single-use physical sessions. Completion includes device
/// helper shutdown. No file or partition is opened by the constructor.</summary>
public sealed partial class DeviceWorkspaces
{
    readonly Target target;
    readonly Func<Target,CancellationToken,Task<Session>> open;
    readonly Func<CancellationToken,DiscoveryReport> inspect;
    int busy;
    public long IndexBytes {get;}

    public DeviceWorkspaces(Target device):this(device,Session.PhysicalAsync,c=>Discovery.Inspect(c)){}
    internal DeviceWorkspaces(Target device,Func<Target,CancellationToken,Task<Session>> open,
        Func<CancellationToken,DiscoveryReport> inspect)
    {
        ArgumentNullException.ThrowIfNull(device);
        device.Validate();
        if(!device.HasHardwareToken)throw new ArgumentException("无法核对设备硬件标识，请重新检测或只读打开。");
        IndexBytes=PartitionIndexFile.ExpectedBytes(device.Size);
        target=device;
        this.open=open;
        this.inspect=inspect;
    }

    /// <summary>A guided pair has one explicit journal and a neighbouring
    /// index. Do not probe, normalize or enumerate the selected directory.</summary>
    public static string CompanionIndex(Guid volume,string workspace)
    {
        WorkspaceFileGuard.CheckPath(workspace);
        string index=Path.ChangeExtension(workspace,".apfsidx");
        Session.ValidatePartitionIndexRequest(volume,index);
        return index;
    }

    /// <summary>Fail early on occupied names before asking for a long scan.
    /// The actual publisher independently checks source and target volumes,
    /// locks the directory and only then creates its own fresh file.</summary>
    public void PreviewNewPair(DeviceVolume volume,string workspace)
    {
        volume.Check(target,volume.VolumeId);
        string index=CompanionIndex(volume.VolumeId,workspace);
        long bytes=checked(IndexBytes+4096);
        WorkspaceFileGuard.PreviewWorkspace(workspace,bytes);
        WorkspaceFileGuard.PreviewNewIndex(index,bytes);
    }

    public Task<IReadOnlyList<DeviceVolume>> VolumesAsync(CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)=>RunAsync<IReadOnlyList<DeviceVolume>>((session,inventory)=>
    {
        var view=session.Preview(session.Layout.Single(),null,cancel,progress);
        var box=view.Container;
        var current=view.Selection;
        var list=current.Volumes;
        if(current.Historical || !current.Log.IsEmpty || !box.Log.IsEmpty ||
            current.Checkpoint.Xid!=box.Latest.Xid || box.BlockSize%target.Sector!=0 ||
            !box.Latest.VolumeIds.SequenceEqual(list.Select(v=>v.Id)) ||
            list.DistinctBy(v=>v.Uuid).Count()!=list.Count)
            throw new IOException("无法完整核对当前检查点和卷列表。请使用只读模式。");
        var volumes=list.Where(v=>v.Unsupported==null && v.Uuid!=Guid.Empty &&
            v.ObjectMap<box.Capacity/box.BlockSize).Select(v=>
            new DeviceVolume(target.PartitionId,box.Uuid,box.Latest.Xid,v.Uuid,v.Xid,v.Name)
                {Files=v.FileCount,Folders=v.DirectoryCount}).ToArray();
        if(volumes.Length==0)throw new IOException("该分区没有可供工作区使用的当前卷。");
        foreach(var item in volumes)item.Check(target,item.VolumeId);
        box.VerifyStable(cancel);
        CheckInventory(inventory());
        return volumes;
    },cancel);

    public Task<PartitionIndexReceipt> CaptureAsync(DeviceVolume volume,string path,string? expectedPartition=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        ArgumentNullException.ThrowIfNull(volume);
        volume.Check(target,volume.VolumeId);
        Session.ValidatePartitionIndexRequest(volume.VolumeId,path,expectedPartition);
        return RunAsync((session,inventory)=>session.CreatePartitionIndex(volume.VolumeId,path,expectedPartition,
            inventory,cancel,progress,volume),cancel,publishes:true);
    }

    public Task<WorkspaceRecoveryResult> PreviewAsync(DeviceRecoveryRequest request,DeviceVolume? selected=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        ReviewAsync(request,selected,false,cancel,progress);

    public Task<WorkspaceRecoveryResult> RecoverAsync(DeviceRecoveryRequest request,DeviceVolume? selected=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        ReviewAsync(request,selected,true,cancel,progress);

    Task<WorkspaceRecoveryResult> ReviewAsync(DeviceRecoveryRequest request,DeviceVolume? selected,bool publish,
        CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Validate(publish);
        selected?.Check(target,request.Volume);
        return ReviewIndexAsync(request.Volume,request.PartitionIndex,request.ExpectedIndex,selected,
            (session,lease)=>publish?DeviceRecovery.Recover(session,lease,request.Workspace,request.Destination!,
                request.ExpectedWorkspace!,cancel,progress):
                DeviceRecovery.Preview(session,lease,request.Workspace,request.Destination,cancel,progress),
            publish,cancel,progress);
    }

    Task<T> ReviewIndexAsync<T>(Guid volume,string index,string expectedIndex,DeviceVolume? selected,
        Func<Session,IndexedPartition,T> action,bool publish,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        return RunAsync((session,inventory)=>
        {
            var lease=session.RestorePartitionIndex(volume,index,expectedIndex,inventory,cancel,progress);
            selected?.Check(lease.Binding);
            var view=session.Inspect(session.Layout.Single(),null,cancel,progress);
            var chosen=view.Selection.Volumes.Single(v=>v.Uuid==volume);
            var catalog=session.Read(chosen,null,cancel,progress);
            if(catalog.Space?.Plan.CanTryWithinBudget==true)session.CheckSpaceWithinBudget(cancel,progress);
            else session.CheckSpace(cancel,progress);
            return action(session,lease);
        },cancel,publishes:publish);
    }

    void CheckInventory(DiscoveryReport report)
    {
        if(report.Skipped.Count!=0)throw new IOException("分区清单不完整，无法排除来源身份冲突。");
        PhysicalSourceBinding.VerifyTarget(target,report.Targets);
    }

    async Task<T> RunAsync<T>(Func<Session,Func<DiscoveryReport>,T> action,CancellationToken cancel,bool publishes=false)
    {
        cancel.ThrowIfCancellationRequested();
        if(Interlocked.Exchange(ref busy,1)!=0)throw new InvalidOperationException("请等待上一次读取和关闭结束。");
        try
        {
            return await Task.Run(async ()=>
            {
                DiscoveryReport Inventory()=>inspect(cancel);
                CheckInventory(Inventory());
                cancel.ThrowIfCancellationRequested();
                Session? session=null;
                Task<HelperExitStatus>? exit=null;
                Exception? failure=null;
                T value=default!;
                try
                {
                    session=await open(target,cancel).ConfigureAwait(false);
                    exit=session.HelperExit;
                    cancel.ThrowIfCancellationRequested();
                    if(exit==null || session.Device==null || !target.Matches(session.Device))
                        throw new IOException("分区读取通道与已选设备不符。");
                    value=action(session,Inventory);
                    if(session.Failed)throw new IOException(session.InterruptionReason??"核对过程中设备已断开。");
                }
                catch(Exception error)
                {
                    failure=error;
                    exit??=Session.GetHelperExit(error);
                }
                finally
                {
                    try{session?.Dispose();}
                    catch(Exception error){failure=new IOException("关闭只读会话失败。请勿使用本次结果。",error);}
                }
                // Dispose retires a verified slice even on a clean close. Read
                // the physical latch, not the post-dispose view's retired state.
                if(exit!=null)
                {
                    bool confirmed=false;
                    try{confirmed=await exit.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false)==HelperExitStatus.Confirmed;}
                    catch(Exception error){failure??=error;}
                    if(!confirmed)
                        throw new IOException("未确认读取助手退出，请勿拔线或使用本次结果。请等待 Windows 确认可安全移除。",failure);
                }
                if(failure!=null)ExceptionDispatchInfo.Throw(failure);
                if(session==null || exit==null || session.InterruptedBeforeClose)
                    throw new IOException("关闭前读取通道已中断或状态不明。请勿使用本次结果。");
                // The atomic non-replacing rename is the point of no return.
                // Suppress success on a real fault even after publication, but
                // leave the independently verified digest available on late cancel.
                if(!publishes)cancel.ThrowIfCancellationRequested();
                return value;
            },cancel).ConfigureAwait(false);
        }
        finally{Volatile.Write(ref busy,0);}
    }
}

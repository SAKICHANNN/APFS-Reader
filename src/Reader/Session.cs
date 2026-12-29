using Apfs.Core;
using Apfs.Device;
using Apfs.Export;
using Apfs.Mount;
using System.Runtime.InteropServices;
using System.Globalization;
namespace Apfs.Reader;

public sealed class View
{
    internal Session Session {get;}
    public Partition Partition {get;}
    public Container Container {get;}
    public Selection Selection {get;}
    internal View(Session session,Partition partition,Container container,Selection selection)
    {Session=session;Partition=partition;Container=container;Selection=selection;}
}
public sealed partial class Session:IDisposable
{
    readonly ISource source;
    readonly object gate=new();
    internal Session(ISource src,string title,string location)
    {
        source=src;Title=title;Location=location;
        Layout=source is PartitionSource h?
            [new(0,h.Length,h.Device.PartitionId,"APFS",h.Device.Sector)]:DiskLayout.Read(src);
        if(source is PartitionSource p)
        {
            p.Interrupted+=Disconnected;
            if(p.Disconnected)
            {
                p.Interrupted-=Disconnected;
                throw new IOException(p.InterruptionReason??"设备在打开时已断开。");
            }
        }
        if(source is SparseBundle bundle)
            bundle.Subscribe(()=>Interrupt("稀疏包或分片目录已变化，或无法继续监测。请重新打开。"));
    }
    public string Title {get;}
    public string Location {get;}
    public Target? Device=>(source as PartitionSource)?.Device;
    /// Null for images. Await after closing the session, never while it is active.
    public Task<HelperExitStatus>? HelperExit=>(source as PartitionSource)?.HelperExit;
    /// After Dispose, an interruption or uncertain helper state at channel
    /// close. A clean command also requires a separately confirmed HelperExit.
    public bool InterruptedBeforeClose=>source is PartitionSource {InterruptedBeforeClose:true};
    /// Null when opening failed before a helper observation was available.
    public static Task<HelperExitStatus>? GetHelperExit(Exception error)=>PartitionSource.GetHelperExit(error);
    public string? InterruptionReason=>(source as PartitionSource)?.InterruptionReason??indexed?.Source.InterruptionReason;
    public IReadOnlyList<Partition> Layout {get;}
    public View? Active {get;private set;}
    public Catalog? Catalog {get;private set;}
    public MountedVolumes? Mount {get=>Volatile.Read(ref field);private set=>Volatile.Write(ref field,value);}
    volatile bool imageFailure;
    public bool Failed=>imageFailure || source is PartitionSource {Disconnected:true} or SparseBundle {Failed:true} or
        LocalPreviewSource {Failed:true} ||
        indexed?.Source.InterruptionReason!=null || Catalog?.Faulted==true;
    public event Action<string>? Error;
    public event Action? Unmounted;
    volatile bool disposed;
    public ImageDetails? ImageInfo=>(source as UdifSource)?.Details;
    public SparseDetails? SparseInfo=>(source as ISparseSource)?.Details;
    public long? ImageFileBytes=>source is ImageSource file ? file.Length : ImageInfo?.StoredBytes??SparseInfo?.StoredBytes;
    public ImageVerification? ImageCheck {get=>Failed?null:field;private set;}
    public ImageVerification CheckImage(CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        lock(gate)
        {
            EnsureCanChange();
            if(!ImageFileBytes.HasValue)throw new InvalidOperationException("只支持本地镜像。");
            ImageCheck=null;
            try{return ImageCheck=ImageVerification.Run(source,cancel,progress);}
            catch(Exception e) when(e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                imageFailure=true;
                if(Catalog!=null)Catalog.Invalidate(e);else Fail(e.Message);
                throw;
            }
        }
    }
    public static Session Image(string path,CancellationToken cancel=default)
    {
        string full=Path.TrimEndingDirectorySeparator(WindowsNames.FullLocalPath(path));
        if(full.Contains(@".sparsebundle\bands\",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("已选中稀疏包中的单个分片。请打开 .sparsebundle 文件夹，以免漏读其他分片。");
        if(full.EndsWith(".sparsebundle",StringComparison.OrdinalIgnoreCase))
        {
            var bundle=new SparseBundle(path,cancel);
            try{return new Session(bundle,Path.GetFileName(bundle.Folder),bundle.Folder);}
            catch{bundle.Dispose();throw;}
        }
        var file=new ImageSource(path,cancel);
        ISource src=file;
        try
        {
            src=SparseFile.Detect(file,cancel)??UdifSource.Open(file,cancel);
            return new Session(src,Path.GetFileName(file.PathName),file.PathName);
        }
        catch{src.Dispose();throw;}
    }
    public static async Task<Session> PhysicalAsync(Target target,CancellationToken cancel=default)
    {
        var src=await PartitionSource.OpenAsync(target,cancel).ConfigureAwait(false);
        return FinishPhysical(src,cancel);
    }
    internal static Session FinishPhysical(PartitionSource src,CancellationToken cancel=default)
    {
        try
        {
            cancel.ThrowIfCancellationRequested();
            return new Session(src,src.Device.Model,src.Device.ToString());
        }
        catch(Exception error){src.AbortOpening(error);throw;}
    }
    // Every catalog fork, including reference versions and retained views,
    // sees the source latch before an asynchronous interrupt is delivered.
    sealed class PhysicalSlice(Slice slice,PartitionSource device):ISource,ISourceInterruption
    {
        public long Length=>slice.Length;
        public void Read(long offset,Span<byte> destination)=>slice.Read(offset,destination);
        public string? InterruptionReason=>device.Disconnected?device.InterruptionReason??"只读通道已关闭。":null;
        public void Dispose()=>slice.Dispose();
    }
    ISource OpenPartition(Partition part)
    {
        if(indexed is {} lease)
        {
            if(!ReferenceEquals(part,Layout.Single()))throw new IOException("索引分区与来源不符。");
            return lease.Source;
        }
        var slice=part.Open(source);
        return source is PartitionSource p?new PhysicalSlice(slice,p):slice;
    }
    void CheckPhysical()
    {
        if(indexed?.Source.InterruptionReason is {} reason)throw new IOException(reason);
        if(source is PartitionSource {Disconnected:true} p)
            throw new IOException(p.InterruptionReason??"只读通道已关闭。");
    }
    public View Inspect(Partition part,ulong? xid=null,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        lock(gate)
        {
            var view=Preview(part,xid,cancel,progress);
            Detach();
            return Active=view;
        }
    }
    public View Preview(Partition part,ulong? xid=null,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        lock(gate)
        {
            EnsureCanChange();
            if(!Layout.Any(p=>ReferenceEquals(p,part)))throw new ArgumentException("无效的分区。");
            var container=Active is {} current && ReferenceEquals(current.Partition,part)?
                current.Container:new Container(OpenPartition(part),cancel);
            CheckIdentity(part,container);
            if(ReferenceEquals(container,Active?.Container))Catalog?.Verify(true,cancel);
            if(indexed is {} lease)
            {
                if(xid!=null && xid!=lease.Binding.CheckpointXid || container.Latest.Xid!=lease.Binding.CheckpointXid ||
                    container.Uuid!=lease.Binding.ContainerId || !container.Uses(lease.Source))
                    throw new IOException("无法用此索引打开其他检查点或容器。");
                xid=lease.Binding.CheckpointXid;
            }
            var selection=xid is ulong x?container.Inspect(container.Checkpoints.SingleOrDefault(c=>c.Xid==x)
                ??throw new InvalidDataException("未找到选定的检查点。"),cancel,progress):container.OpenBest(cancel,progress);
            CheckPhysical();
            return new(this,part,container,selection);
        }
    }
    public Catalog Read(VolumeHeader volume,Snapshot? snapshot=null,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)
    {
        CheckPhysical();
        return Read(Active??throw new InvalidOperationException("请先选择分区。"),volume,snapshot,cancel,progress);
    }
    public Catalog Read(View view,VolumeHeader volume,Snapshot? snapshot=null,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)
    {
        lock(gate)
        {
            EnsureCanChange();
            if(!ReferenceEquals(view.Session,this))throw new ArgumentException("分区与当前会话不匹配。");
            CheckIdentity(view.Partition,view.Container);
            CheckIndexedSelection(view,volume,snapshot);
            if(snapshot!=null && !ReferenceEquals(snapshot.Origin,volume))throw new ArgumentException("快照与所选卷不匹配。");
            var catalog=snapshot==null?view.Selection.Read(volume,cancel,progress):view.Selection.Read(snapshot,cancel,progress);
            RestrictOlder(view,catalog,cancel,progress);
            RememberIndex(view,catalog,cancel);
            CheckPhysical();
            Detach();
            Active=view;
            if(indexed!=null)indexed.Source.Invalidated+=catalog.Invalidate;
            catalog.Invalidated+=Fail;
            return Catalog=catalog;
        }
    }
    public SpaceReview CheckSpace(CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
        =>CheckSpaceCore(false,cancel,progress);
    public SpaceReview CheckSpaceWithinBudget(CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
        =>CheckSpaceCore(true,cancel,progress);
    SpaceReview CheckSpaceCore(bool trial,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        lock(gate)
        {
            EnsureCanChange();
            if(Active==null || Catalog==null)throw new InvalidOperationException("请先选择并读取目录。");
            SpaceReview review;
            try
            {
                review=trial?Active.Selection.CheckSpaceWithinBudget(Catalog,cancel,progress):
                    Active.Selection.CheckSpace(Catalog,cancel,progress);
            }
            catch(SpaceBudgetExceededException){CheckPhysical();throw;}
            CheckPhysical();
            return review;
        }
    }
    internal MountRole SingleMountRole=>LocalPreviewGeneration==null?MountRole.Single:MountRole.EarlierLocal;

    public MountedVolumes Attach(char letter,bool acknowledge=false,bool resourceStreams=false)
    {
        lock(gate)
        {
            EnsureCanChange();
            var catalog=Catalog??throw new InvalidOperationException("请先选择并读取目录。");
            return Watch(MountedVolumes.Open(catalog,letter,acknowledge,resourceStreams:resourceStreams,
                singleRole:SingleMountRole));
        }
    }
    /// <summary>Expose this catalog through one temporary, read-only folder until the session detaches.</summary>
    public MountedVolumes AttachFolder(bool acknowledge=false,bool resourceStreams=false)
        =>AttachFolder(WorkspaceFileGuard.FolderLocation.ForUser,acknowledge,resourceStreams);

    internal MountedVolumes AttachFolder(Func<IMountFolder> reserve,bool acknowledge=false,bool resourceStreams=false)
    {
        lock(gate)
        {
            EnsureCanChange();
            var catalog=Catalog??throw new InvalidOperationException("请先选择并读取目录。");
            return Watch(MountedVolumes.OpenFolder(catalog,reserve,acknowledge,resourceStreams,SingleMountRole));
        }
    }
    public MountedVolumes AttachBoth(VersionComparison pair,char currentLetter,char referenceLetter,
        bool acknowledge=false,bool resourceStreams=false)
    {
        lock(gate)
        {
            EnsureComparison(pair,default);
            return Watch(MountedVolumes.Open(pair.CurrentTree,currentLetter,acknowledge,pair,referenceLetter,resourceStreams));
        }
    }
    MountedVolumes Watch(MountedVolumes mount)
    {
        Mount=mount;
        mount.Stopped+=SignalUnmounted;
        if(mount.Ready && !Failed)return mount;
        mount.Stopped-=SignalUnmounted;
        mount.Dispose();
        Mount=null;
        throw new IOException(InterruptionReason??"挂载期间来源或盘符已断开。");
    }
    public CopyPlan Plan(IEnumerable<Entry> files,CancellationToken cancel=default,bool includeAttributes=false)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            CheckPhysical();
            if(Failed)throw new IOException("来源已停止读取，请重新打开。");
            var plan=new CopyPlan(Catalog??throw new InvalidOperationException("请先读取卷。"),files,Device?.DiskNumber,cancel,includeAttributes);
            CheckPhysical();
            return plan;
        }
    }
    public void Unmount()
    {
        MountedVolumes? drive;
        lock(gate)
        {
            drive=Mount;
            if(drive==null)return;
        }
        drive.Dispose();
        // Another caller may have finished disposal but not yet delivered Stopped.
        SignalUnmounted(drive);
    }
    void SignalUnmounted(MountedVolumes drive)
    {
        lock(gate)
        {
            drive.Stopped-=SignalUnmounted;
            if(!ReferenceEquals(Mount,drive))return;
            Mount=null;
        }
        Unmounted?.Invoke();
    }
    void Disconnected()=>Interrupt(InterruptionReason??"只读通道已断开，已停止读取。");
    void Interrupt(string message)
    {
        Catalog? catalog;
        lock(gate)
        {
            if(disposed)return;
            catalog=Catalog;
        }
        if(catalog!=null)catalog.Invalidate(new IOException(message));else Fail(message);
    }
    void Fail(string message)
    {
        if(source is PartitionSource && Monitor.IsEntered(gate))
        {
            // Verification can fail synchronously inside a session operation.
            // A handler may dispose this session or wait for an unmount.
            ThreadPool.UnsafeQueueUserWorkItem(_=>Fail(message),0,false);
            return;
        }
        if(disposed)return;
        ImageCheck=null;
        Error?.Invoke(InterruptionReason??message);
        if(Mount is {} drive)ThreadPool.QueueUserWorkItem(_=>
        {
            try{drive.Dispose();}catch(Exception ex){Error?.Invoke(ex.Message);}
        });
    }
    void EnsureCanChange()
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        CheckPhysical();
        if(preparingIndex)throw new InvalidOperationException("分区索引正在核对中。");
        if(Mount!=null)throw new InvalidOperationException("请先卸载本程序的只读盘，再切换分区或卷。");
        if(Failed)throw new IOException("来源已断开或发生变化，请重新打开。");
    }
    void Detach()
    {
        if(Catalog!=null)
        {
            Catalog.Invalidated-=Fail;
            if(indexed!=null)indexed.Source.Invalidated-=Catalog.Invalidate;
        }
        Catalog=null;
    }
    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;
            disposed=true;
            if(source is PartitionSource p)p.Interrupted-=Disconnected;
            Detach();
            Active=null;
            guards.Clear();
            footprints.Clear();
        }
        try{Unmount();}
        finally
        {
            try{indexed?.Dispose();}
            finally{source.Dispose();}
        }
    }
}

public static class Display
{
    public static string Allocation(AllocationCheck? check)=>check switch
    {
        AllocationCheck.NoExternalData=>"无独立数据块",
        AllocationCheck.Matched=>"分配记录相符",
        AllocationCheck.Shared=>"共享或克隆，未判断独占归属",
        AllocationCheck.NotChecked=>"归属未核实",
        AllocationCheck.Conflict=>"块被标为空闲，已拦截",
        AllocationCheck.IndexOverlap=>"与较新索引位置重叠，已拦截",
        _=>"—"
    };
    public static string Size(long n)=>Size((decimal)n);
    public static string Size(decimal n)
    {
        string[] units=["B","KB","MB","GB","TB","PB","EB"];
        if(n<0)return "—";
        decimal f=n;int i=0;
        while(f>=1000 && i<units.Length-1){i++;f/=1000;}
        return i==0?$"{f} B":f.ToString(f>=100?"0":f>=10?"0.#":"0.##",CultureInfo.InvariantCulture)+" "+units[i];
    }
    public static string Stamp(DateTime? utc)=>utc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture)??"—";
    public static string Gap(Entry folder)
    {
        if(folder.MissingBranches==0)return "";
        string total=folder.ReportedChildren is int expected?$"目录记录 {expected:N0} 项，":"";
        return $"此目录有 {folder.MissingBranches:N0} 个索引分支未读到。{total}当前列出 {folder.Children.Count:N0} 项。";
    }
    public static string Error(Exception err)=>err switch
    {
        OperationCanceledException=>"操作已取消。",
        UnauthorizedAccessException=>"Windows 拒绝访问，请检查所选位置的权限。",
        FileNotFoundException f=>"找不到文件。"+Path.GetFileName(f.FileName),
        COMException c=>$"Windows 存储服务暂时无法返回设备清单（0x{c.ErrorCode:X8}）。",
        OverflowException=>"磁盘记录的数值超出安全范围，已停止。",
        _=>err.Message
    };
    public static string SpaceResult(SpaceReview r)
    {
        if(!r.Complete)return "分配表核对未完成。"+r.Failure;
        string status=r.Consistent?"分配记录相符":"分配记录存在差异";
        return $"{status}。检查点 {r.Checkpoint}，核对 {r.Chunks:N0} 个块组、{r.ComparedStreams:N0} 个数据流。"+
            $"记录空闲 {Size(r.ReportedFreeBytes)}，复算 {Size(r.CountedFreeBytes!.Value)}。"+
            (r.Consistent?"":$"计数不符 {r.CountMismatches:N0} 组，标为空闲的保留块 {r.FreeReservedBlocks:N0} 个，索引引用块 {r.FreeIndexBlocks:N0} 个。"+
                $"拦截 {r.BlockedFiles:N0} 个文件、{r.BlockedAttributes:N0} 项附加数据、{r.BlockedCandidates:N0} 条候选。")+
            "未核对文件内容。";
    }
    public static string IdentitySummary(CatalogStats stats)=>
        (stats.AmbiguousPaths>0?$"已拦截 {stats.AmbiguousPaths:N0} 条归属冲突的路径。":"")+
        (stats.IdentityNotices>0?$"有 {stats.IdentityNotices:N0} 条路径的名称与归属待核对。":"");
    public static string Risk(Catalog c,bool includeMethod=true)
    {
        var parts=new List<string>();
        if(c.Historical)parts.Add("该目录来自旧检查点。原有数据块可能已被复用，文件内容可能与当时不同。");
        if(c.IndexProtection is {} protectedFiles)
            parts.Add($"已拦截与较新索引位置或管理区重叠的 {protectedFiles.BlockedStreams:N0} 个数据流。");
        if(c.Allocations.Conflicts>0)parts.Add($"已拦截 {c.Allocations.Conflicts:N0} 个与分配记录冲突的数据流。");
        if(c.SpaceReview is {Consistent:false} review)
        {
            if(!review.Complete)parts.Add("未能核对分配表。"+review.Failure);
            else
            {
                if(review.FreeIndexBlocks>0)
                    parts.Add($"索引引用的 {review.FreeIndexBlocks:N0} 个块标为空闲。此处只核对了分配记录，无法据此判断文件内容。");
                if(review.BlockedStreams>0)
                    parts.Add($"分配位图存在冲突，已拦截 {review.BlockedStreams:N0} 个数据流。");
                if(review.CountMismatches>0 || review.FreeReservedBlocks>0 || review.CountedFreeBytes!=review.ReportedFreeBytes)
                    parts.Add("空间管理记录不一致，无法确认空闲量。");
            }
        }
        if(c.Log.Partial)parts.Add("索引有缺口或矛盾，可能缺少文件或目录。");
        if(c.Stats.PathsToReview>0)
            parts.Add(IdentitySummary(c.Stats)+"请在整卷中筛选「名称与归属」。资源管理器不会标出名称提示。");
        if(c.Stats.Unavailable>0)parts.Add($"整卷共有 {c.Stats.Unavailable:N0} 项不可直接读取，包括链接或异常条目。");
        if(includeMethod)parts.Add("校验复制会比较源端两次读取与副本的哈希。要确认原始内容，还需要可信的旧哈希或另一份原件。");
        return string.Join("\n",parts);
    }
}

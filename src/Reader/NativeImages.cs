using System.Text;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;

namespace Apfs.Reader;

/// <summary>The digest is of the entire newly created file, verified on the staging handle.</summary>
public sealed record ImageResult(string Path,string Label,long Bytes,string Sha256,Guid ContainerId,Guid VolumeId,
    int Files,int Folders,long DataBytes,long FreeBytes,string? SourceSha256,string? WorkspaceSha256,long? Generation);

/// <summary>
/// Create a new unencrypted, single-volume APFS file. No physical devices, in-place
/// updates, snapshot conversions or general repacking of arbitrary APFS metadata.
/// </summary>
public static class NativeImages
{
    const int MiB=1<<20;
    public static IReadOnlyList<int> SizesMiB {get;}=Array.AsReadOnly<int>(
        [4,16,64,128,192,512,1024,4096,16384,65536]);

    /// <summary>Validate only the spelling. Does not resolve or open the selected path.</summary>
    public static void ValidateTargetPath(string destination)=>WorkspaceFileGuard.CheckImagePath(destination);

    static void RequireSize(int value)
    {
        if(!SizesMiB.Contains(value))
            throw new ArgumentOutOfRangeException(nameof(value),"请选择支持的 APFS 镜像容量，单位为 MiB。");
    }

    static void RequireLabel(string value)
    {
        if(string.IsNullOrWhiteSpace(value) || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) ||
            WindowsNames.HasDisplayControl(value) || value.AsSpan().ContainsAny('/','\\',':') ||
            new UTF8Encoding(false,true).GetByteCount(value)>255)
            throw new ArgumentException("卷标不能含首尾空白、控制字符、路径分隔符或冒号。UTF-8 编码最多 255 字节。");
    }

    static void Report(IProgress<ScanProgress>? progress,CancellationToken cancel,string action,long count=0,long? total=null)
    {
        cancel.ThrowIfCancellationRequested();
        progress?.Report(new(action,count,total));
        cancel.ThrowIfCancellationRequested();
    }

    public static ImageResult Create(string destination,int sizeMiB,string label="APFS",
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        Blank(destination,sizeMiB,label,cancel,progress,ImageAllocation.Dense);

    /// <summary>
    /// Create an ordinary flat APFS image in a new NTFS sparse file.
    /// A copy that expands the unused ranges needs the full logical size.
    /// </summary>
    public static ImageResult CreateSparse(string destination,int sizeMiB,string label="APFS",
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        Blank(destination,sizeMiB,label,cancel,progress,ImageAllocation.SparseExport);

    internal static ImageResult CreateSeed(string destination,int sizeMiB,string label,CancellationToken cancel,
        IProgress<ScanProgress>? progress=null)=>
        Blank(destination,sizeMiB,label,cancel,progress,FreshImageFile.SeedAllowance((long)sizeMiB<<20)>0?
            ImageAllocation.SparseSeed:ImageAllocation.Dense);

    static ImageResult Blank(string destination,int sizeMiB,string label,CancellationToken cancel,
        IProgress<ScanProgress>? progress,ImageAllocation storage)
    {
        cancel.ThrowIfCancellationRequested();
        WorkspaceFileGuard.CheckImagePath(destination);
        RequireSize(sizeMiB);
        RequireLabel(label);
        Report(progress,cancel,"准备空白 APFS 卷");
        ulong created=checked((ulong)(DateTime.UtcNow-DateTime.UnixEpoch).Ticks*100);
        using var image=new FreshImage(sizeMiB,Guid.NewGuid(),Guid.NewGuid(),label,created,[],
            static (_,_,_)=>throw new InvalidDataException("空白镜像出现未计划的数据区段。"));
        return Publish(image,destination,label,null,null,null,cancel,progress,storage);
    }

    // A display filter only. Mount identity, activity, complete source geometry,
    // exact source bytes and the workspace receipt are checked separately.
    public static bool CanDetachAndSave(DriveStatus drive)=>
        DriveController.IsSaveCandidate(drive) && drive.WorkspaceSha256==null;

    /// <summary>Preflight a new file, then close exactly the selected editable drive.
    /// A successful receipt can be used again if saving is cancelled or fails.</summary>
    public static async Task<DetachedWorkspace> PrepareSaveAsync(DriveStatus drive,string destination,int? sizeMiB=null,
        CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        if(drive.ReadOnly)throw new IOException("只读盘符没有可另存的工作区，未卸载。");
        if(!CanDetachAndSave(drive))
            throw new IOException("该盘符不符合标准新卷的另存条件，未卸载。");
        if(drive.LocalDrive && sizeMiB!=null)throw new ArgumentException("Local drives use automatic sizing.");
        if(sizeMiB is int size)RequireSize(size);
        long bytes=sizeMiB==null?drive.Capacity:(long)sizeMiB.Value*MiB;
        await Task.Run(()=>WorkspaceFileGuard.PreviewImage(destination,bytes),cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if(drive.LocalDrive)
            return await DriveController.DetachForExportAsync(drive,cancel,
                plan=>WorkspaceFileGuard.PreviewImage(destination,plan.Prefix)).ConfigureAwait(false);
        return await DriveController.DetachWorkspaceAsync(drive,cancel).ConfigureAwait(false);
    }

    public static ImageResult SaveDetached(DetachedWorkspace receipt,string destination,int? sizeMiB=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        if(receipt.Status.WorkspaceSha256 is not {Length:64} sha)
            throw new InvalidDataException("卸载回执缺少工作区摘要，未另存。");
        cancel.ThrowIfCancellationRequested();
        DriveController.CheckSavePaths(receipt.Status,receipt.Image,receipt.Workspace);
        if(!HasImageWorkspaceReceipt(receipt.Status))
            throw new InvalidDataException("工作区卸载回执未通过核对，未另存。");
        bool local=receipt.Status.LocalDrive;
        if(local && sizeMiB!=null)throw new ArgumentException("Local drives use automatic sizing.");
        return SaveCore(receipt.Image,receipt.Workspace,destination,sizeMiB,sha,receipt.Status,cancel,progress,
            sparse:local,fit:local);
    }

    public static bool HasImageWorkspaceReceipt(DriveStatus s)=>s is
        {SourceKind:"image",ReadOnly:false,DeviceWorkspace:null,ResourceStreams:false,Snapshot:null,
            OpenReadHandles:0,ActiveReads:0,RecoveredTailBytes:0,WorkspaceSha256:not null,
            WorkspaceName:{Length:>0},SourceName:{Length:>0},Checkpoint:>0,VolumeXid:>0} &&
        s.VolumeId!=Guid.Empty && s.ContainerId!=Guid.Empty && s.SessionId!=Guid.Empty &&
        NativeVolumes.Valid(s,true) && DriveController.ValidReceipt(s,true);

    public static ImageResult Save(string image,string workspace,string destination,int? sizeMiB=null,
        string? expectedWorkspace=null,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        SaveCore(image,workspace,destination,sizeMiB,expectedWorkspace,null,cancel,progress);

    /// <summary>
    /// Save a closed workspace to a new flat APFS image. Reserve the entire
    /// live prefix on NTFS and verify all bytes including the unallocated tail.
    /// </summary>
    public static ImageResult SaveSparse(string image,string workspace,string destination,int? sizeMiB=null,
        string? expectedWorkspace=null,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        SaveCore(image,workspace,destination,sizeMiB,expectedWorkspace,null,cancel,progress,true);

    /// <summary>
    /// Save a closed workspace in the smallest supported standalone image
    /// that holds the complete layout and its required free space.
    /// </summary>
    public static ImageResult SaveFitted(string image,string workspace,string destination,bool sparse=false,
        string? expectedWorkspace=null,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        SaveCore(image,workspace,destination,null,expectedWorkspace,null,cancel,progress,sparse,fit:true);

    /// <summary>
    /// Save a detached local drive into a new fitted sparse image. Keep a
    /// supplied check mandatory through publication. Passing null explicitly
    /// requests an inspection copy with no proof that this is the latest
    /// workspace. Neither route issues a new check or connects a drive.
    /// </summary>
    public static ImageResult SaveLocalCopy(string workspace,string destination,string? expectedWorkspace,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        SaveCore(LocalDrives.StarterPath(workspace),workspace,destination,null,expectedWorkspace,null,
            cancel,progress,sparse:true,fit:true,localPair:true);

    static ImageResult SaveCore(string image,string workspace,string destination,int? sizeMiB,
        string? expectedWorkspace,DriveStatus? handoff,CancellationToken cancel,IProgress<ScanProgress>? progress,
        bool sparse=false,bool fit=false,bool localPair=false)
    {
        cancel.ThrowIfCancellationRequested();
        if(localPair && (!fit || !sparse || handoff!=null) ||
            fit && (handoff is {LocalDrive:false} || sizeMiB!=null) ||
            handoff is {LocalDrive:true} && (!fit || !sparse))throw new InvalidOperationException();
        WorkspaceFileGuard.CheckImagePath(image);
        WorkspaceFileGuard.CheckPath(workspace);
        WorkspaceFileGuard.CheckImagePath(destination);
        if(image.Equals(destination,StringComparison.OrdinalIgnoreCase))
            throw new IOException("请为另存的镜像选用新的文件名。");
        if(sizeMiB!=null)RequireSize(sizeMiB.Value);
        if(expectedWorkspace!=null && (expectedWorkspace.Length!=64 || !expectedWorkspace.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("请提供先前保存的完整工作区 SHA-256。");

        // The caller cannot share a live tree here. A mounted workspace owns
        // the only handle, including while dirty mappings are still draining.
        Report(progress,cancel,"独占打开已卸载的工作区");
        using var pin=WorkspaceFileGuard.Examine(workspace);
        using var session=Session.Image(image,cancel);
        const string layout="只能另存由本程序创建并保持原样的单卷 APFS 镜像。";
        if(session.Layout.Count!=1)throw new NotSupportedException(layout);
        var view=session.Inspect(session.Layout.Single(),cancel:cancel,progress:progress);
        ulong xid=view.Container.Latest.Xid;
        if(view.Selection.Volumes.Count!=1 || view.Selection.Historical || xid is 0 or >int.MaxValue ||
            view.Selection.Checkpoint.Xid!=xid || view.Selection.Volumes.Single().Xid!=xid ||
            xid>1 && !NativeVolumes.SizesMiB.Any(mib=>(long)mib*MiB==view.Partition.Length) ||
            view.Partition.Start!=0 || view.Partition.Length%MiB!=0 ||
            !SizesMiB.Any(mib=>(long)mib*MiB==view.Partition.Length))throw new NotSupportedException(layout);
        if(xid>1 && expectedWorkspace==null)
            throw new InvalidDataException("已编辑的卷需要工作区 SHA-256。请核对原件及改动，使用本次工作区的卸载回执。");
        var catalog=session.Read(view.Selection.Volumes.Single(),cancel:cancel,progress:progress);
        string label=catalog.Volume.Name;
        RequireLabel(label);
        session.CheckSpace(cancel,progress);
        string identity=session.WorkspaceIdentity(cancel,progress);
        string sourceHash=session.ImageCheck!.StoredSha256;
        using var log=new WorkspaceLog(pin.Stream,identity,false,cancel);
        var receipt=WorkspaceReceipt.Capture(log,pin.Stream,identity,expectedWorkspace,cancel,progress);
        if(handoff!=null && (handoff.VolumeId!=catalog.Volume.Uuid || handoff.ContainerId!=view.Container.Uuid ||
            handoff.Checkpoint!=xid || handoff.VolumeXid!=catalog.Volume.Xid || handoff.VolumeName!=label ||
            handoff.Capacity!=catalog.Capacity || handoff.WorkspaceBytes!=receipt.Bytes ||
            handoff.WorkspaceGeneration!=receipt.Generation || handoff.PublishedWorkspace!=(xid>1)))
            throw new InvalidDataException("镜像、卷版本或工作区与本次卸载回执不一致，未另存。");
        Report(progress,cancel,"重放已提交的工作区，核对目录和来源格式");
        var tree=new WorkspaceTree(catalog,log,static ()=>0,cancel,imageAttributes:true);
        if(localPair)LocalDrives.CheckForExport(workspace,session,tree,cancel);
        // The caller's expected log digest binds the full source image and
        // selected volume through WorkspaceIdentity. A fresh export copies
        // only the current namespace and does not reuse any allocation history.
        using var output=FreshWorkspace.Export(session,tree,sizeMiB,cancel,xid>1?receipt:null,fit);
        void FinalCheck()
        {
            Report(progress,cancel,"再次核对输入镜像及工作区");
            output.VerifyWorkspace(cancel);
            if(WorkspaceReceipt.Capture(log,pin.Stream,identity,receipt.Sha256,cancel,progress)!=receipt)
                throw new IOException("另存期间工作区已变化，未发布新镜像。");
        }
        return Publish(output,destination,label,sourceHash,receipt,FinalCheck,cancel,progress,
            sparse?ImageAllocation.SparseExport:ImageAllocation.Dense);
    }

    static ImageResult Publish(FreshImage image,string destination,string label,string? sourceHash,
        WorkspaceReceipt? receipt,Action? verifyInputs,CancellationToken cancel,IProgress<ScanProgress>? progress,
        ImageAllocation storage=ImageAllocation.Dense)
    {
        cancel.ThrowIfCancellationRequested();
        if(storage==ImageAllocation.SparseSeed && (sourceHash!=null || receipt!=null || verifyInputs!=null ||
            FreshImageFile.SeedAllowance(image.Length)==0 || image.UsedBytes>FreshImageFile.SeedAllowance(image.Length)))
            throw new InvalidOperationException("仅空白底本可使用稀疏初始化。");
        using var stage=storage switch
        {
            ImageAllocation.Dense=>FreshImageFile.Create(destination,image.Length),
            ImageAllocation.SparseSeed=>FreshImageFile.CreateSeed(destination,image.Length),
            ImageAllocation.SparseExport=>FreshImageFile.CreateSparse(destination,image),
            _=>throw new ArgumentOutOfRangeException(nameof(storage))
        };
        var buffer=new byte[MiB];
        try
        {
            Report(progress,cancel,"写入新镜像",0,image.Length);
            while(stage.Written<image.Length)
            {
                cancel.ThrowIfCancellationRequested();
                var slice=buffer.AsSpan(0,(int)Math.Min(image.Length-stage.Written,MiB));
                image.Read(stage.Written,slice);
                stage.Append(slice);
                if(stage.Written==image.Length || stage.Written%(16L*MiB)==0)
                    Report(progress,cancel,"写入新镜像",stage.Written,image.Length);
            }
            ImageResult result;
            using(var sealedFile=stage.Seal(cancel,progress))
            {
                Report(progress,cancel,"解析写出的 APFS 目录并核对文件内容");
                result=Inspect(image,sealedFile,destination,label,stage.Sha256,sourceHash,receipt,cancel,progress);
            }
            verifyInputs?.Invoke();
            // No callbacks after this point. Cancellation must not turn a
            // successful final rename into a reported failure.
            stage.Commit(cancel);
            return result;
        }
        catch(OperationCanceledException e) when(cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException($"已取消，未发布新镜像。请勿使用临时文件 {stage.PartialPath}。",e,cancel);
        }
        catch(Exception e)
        {
            throw new IOException($"新镜像未发布。请勿使用临时文件 {stage.PartialPath}。{e.Message}",e);
        }
        finally{Array.Clear(buffer);}
    }

    static ImageResult Inspect(FreshImage image,ISource file,string path,string label,string hash,string? sourceHash,
        WorkspaceReceipt? receipt,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        var container=new Container(file);
        var view=container.OpenBest(cancel);
        if(file.Length!=image.Length || container.Uuid!=image.ContainerId || container.Latest.Xid!=1 ||
            view.Volumes.Count!=1 || view.Volumes.Single().Uuid!=image.VolumeUuid)
            throw new InvalidDataException("写入后读取的 APFS 容器或卷身份不一致。");
        var catalog=view.Read(view.Volumes.Single(),cancel,progress);
        var review=view.CheckSpace(catalog,cancel,progress);
        FreshWorkspace.Healthy(catalog);
        ulong time=image.Created;
        if(review.CountedFreeBytes!=image.Length-image.UsedBytes || review.ReportedFreeBytes!=review.CountedFreeBytes ||
            catalog.Volume.Name!=label || FreshWorkspace.Describe(catalog.Root)!=new FreshItem(2,1,"",true,0,time,time,time,time))
            throw new InvalidDataException("写入后读取的卷名、可用空间或根目录不一致。");
        if(receipt!=null)
        {
            if(image.ValidateTree==null)throw new InvalidDataException("缺少工作区目录核对计划。");
            image.ValidateTree(catalog,cancel);
        }
        else if(catalog.Root.Children.Count!=0 || image.ValidateTree!=null)
            throw new InvalidDataException("空白镜像包含未计划的文件。");

        int files=0,folders=0;
        long bytes=0;
        foreach(var entry in catalog.Root.Descendants())
        {
            cancel.ThrowIfCancellationRequested();
            if(entry.IsFolder)folders++;
            else{files++;bytes=checked(bytes+entry.Length);}
        }
        catalog.Verify(true,cancel);
        return new(path,label,file.Length,hash,container.Uuid,catalog.Volume.Uuid,files,folders,bytes,
            review.ReportedFreeBytes,sourceHash,receipt?.Sha256,receipt?.Generation);
    }
}

using Apfs.Core;
using System.Text.Json.Serialization;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

/// <summary>One explicitly chosen APFS view. Relative names are resolved by the manager only.</summary>
public sealed record DriveRequest
{
    public bool Demo {get;init;}
    public string[] Images {get;init;}=[];
    public Target? Device {get;init;}
    public char? Letter {get;init;}
    public int? Partition {get;init;}
    public Guid? Volume {get;init;}
    public ulong? Checkpoint {get;init;}
    public ulong? Snapshot {get;init;}
    public bool AllowPartial {get;init;}
    public bool ResourceStreams {get;init;}
    public bool CheckSpace {get;init;}
    public string? Workspace {get;init;}
    public bool CreateWorkspace {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalDrive {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? PartitionIndex {get;init;}
    // Only the preview API sets this marker. Null means an ordinary request.
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal bool? PreviewWithCheck {get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal long? PreviewGeneration {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedIndex {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? ExpectedWorkspace {get;init;}

    // Native volume requests supply this pair. The worker repeats all
    // checks, including the digest of the read-only source.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeTarget {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeBaseSha256 {get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal NativePrevious? Previous {get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal NativeDiskLayout? NativeDisk {get;init;}
    // Bind the geometry selected for a continuation across the wire. The
    // worker also checks both against the actual pinned file before staging.
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal long? HistoryBytes {get;init;}
    // The existing volume size always excludes GPT padding. NativeBaseSha256
    // covers the complete source file. For disks, bind the original layout
    // and APFS digest separately from the requested destination layout.
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal long? NativeExistingBytes {get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal ReopenDisk? NativeExistingDisk {get;init;}

    public Guid? ExpectedContainer {get;init;}
    public ulong? ExpectedVolumeXid {get;init;}

    /// <summary>Validate device journal arguments without opening any file or device.</summary>
    public static void ValidateDeviceWorkspace(Guid volume,string partitionIndex,string expectedIndex,
        string workspace,bool create,string? expectedWorkspace=null)
    {
        Session.ValidatePartitionIndexRequest(volume,partitionIndex);
        IndexedPartition.ValidatePin(expectedIndex);
        try{WorkspaceFileGuard.CheckPath(workspace);}
        catch(IOException ex){throw new ArgumentException(ex.Message,nameof(workspace),ex);}
        if(create!=(expectedWorkspace==null))
            throw new ArgumentException("新建工作区无需工作区摘要。重开必须提供上次卸载的完整工作区 SHA-256。");
        if(expectedWorkspace==null)return;
        IndexedPartition.ValidatePin(expectedWorkspace);
        if(string.Equals(expectedWorkspace,expectedIndex,StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("索引和工作区须分别使用对应的摘要。");
    }

    /// <summary>Capture identities while the manager still holds the source open.</summary>
    public static DriveRequest FromSession(Session session)
    {
        if(session is {IsLocalPreview:true})
            throw new NotSupportedException("A read-only preview cannot be reused as its source image.");
        if(session is not {Failed:false,HasPartitionIndex:false,Active:{} view,Catalog:{} catalog})
            throw new IOException("请先选择一个可用的 APFS 卷。");
        bool demo=session.Device==null && session.Location.Equals(Session.DemoPath,StringComparison.OrdinalIgnoreCase);
        int part=session.Layout.ToList().IndexOf(view.Partition);
        if(part<0 || catalog.Faulted)throw new IOException("当前选择已失效，请重新打开来源。");
        return new DriveRequest
        {
            Demo=demo,Device=session.Device,
            Images=session.Device!=null || demo?[]:session.SegmentFiles.Count>0?[..session.SegmentFiles]:[session.Location],
            Partition=session.Device==null?part+1:null,Volume=catalog.Volume.Uuid,Checkpoint=view.Selection.Checkpoint.Xid,
            Snapshot=catalog.Snapshot?.Xid,ExpectedVolumeXid=catalog.Volume.Xid,ExpectedContainer=view.Container.Uuid,
            CheckSpace=catalog.SpaceReview!=null
        }.Validate(false);
    }

    internal (int Index,View View,VolumeHeader Chosen) SelectVolume(Session session,CancellationToken cancel)
    {
        if(session.Layout.Count!=1 && Partition==null)
            throw new ArgumentException("请先检查镜像的分区列表，再选择一个 APFS 分区。");
        int index=(Partition??1)-1;
        if(index<0 || index>=session.Layout.Count)throw new ArgumentException("指定的分区不在此镜像中。");
        var view=session.Inspect(session.Layout[index],Checkpoint,cancel);
        if(ExpectedContainer.HasValue && ExpectedContainer!=view.Container.Uuid)
            throw new IOException("APFS 容器已经变化，请重新选择。");
        var volumes=view.Selection.Volumes.Where(v=>!Volume.HasValue || Volume==v.Uuid).ToArray();
        if(volumes.Length!=1)throw new ArgumentException("请从该检查点的可用卷中明确选择一个卷。");
        var chosen=volumes.Single();
        if(chosen.Unsupported!=null)throw new NotSupportedException(chosen.Unsupported);
        return (index,view,chosen);
    }

    /// <summary>Open a matching offline image for a workspace check or verified compact copy.</summary>
    public WorkspaceMaintenanceResult MaintainWorkspace(string file,string? destination=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null,bool measureDigest=false)=>
        MaintainCore(file,destination,cancel,progress,measureDigest,null);

    /// <summary>Compact only the exact, separately recorded version of an image workspace.</summary>
    public WorkspaceMaintenanceResult RepackVerifiedWorkspace(string file,string destination,string expectedSha256,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        MaintainCore(file,destination??throw new ArgumentNullException(nameof(destination)),cancel,progress,false,
            ImageWorkspaceOpen.NormalizeDigest(expectedSha256));

    WorkspaceMaintenanceResult MaintainCore(string file,string? destination,CancellationToken cancel,
        IProgress<ScanProgress>? progress,bool measureDigest,string? expected)
    {
        if(destination!=null && measureDigest)throw new ArgumentException("请单独核对工作区摘要。");
        var request=(this with {Workspace=file,CreateWorkspace=false}).Validate(false);
        if(request.Device!=null || request.Snapshot!=null || request.Images.Length>1)
            throw new InvalidOperationException("工作区维护只支持当前卷的平面镜像或示例。");
        if(destination!=null)
        {
            WorkspaceFileGuard.CheckPath(destination);
            if(destination.Equals(file,StringComparison.OrdinalIgnoreCase) ||
                request.Images.Contains(destination,StringComparer.OrdinalIgnoreCase))
                throw new IOException("请选择与工作区和原镜像不同的另存路径。");
        }
        using var session=request.Demo?Session.Demo(cancel):Session.Image(request.Images.Single(),cancel);
        var (_,_,chosen)=request.SelectVolume(session,cancel);
        var catalog=session.Read(chosen,null,cancel,progress);
        if(request.ExpectedVolumeXid.HasValue && request.ExpectedVolumeXid!=catalog.Volume.Xid)
            throw new IOException("所选卷的版本已变化，请重新选择。");
        return measureDigest?session.ValidateWorkspaceWithDigest(file,cancel,progress):
            destination==null?session.ValidateWorkspace(file,cancel,progress):
            expected!=null?session.RepackVerifiedWorkspace(file,destination,expected,cancel,progress):
            session.RepackWorkspace(file,destination,cancel,progress);
    }

    internal DriveRequest Validate(bool incoming)
    {
        if(Images==null || Images.Length>Session.MaxImageSegments ||
            (Demo?1:0)+(Device!=null?1:0)+(Images.Length>0?1:0)!=1)
            throw new ArgumentException("请指定一个挂载来源。");
        if(Partition is <1 || Demo && Partition is >1 || Device!=null && Partition!=null ||
            Checkpoint==0 || Snapshot==0 || Volume==Guid.Empty)
            throw new ArgumentException("请核对挂载的分区、卷和版本。");
        if(CreateWorkspace && Workspace==null)throw new ArgumentException("请选择新的本地工作区文件。");
        if(PreviewWithCheck!=null || PreviewGeneration!=null)LocalPreviewOpen.Validate(this);
        if(LocalDrive)LocalDrives.Validate(this);
        DeviceWorkspace.Validate(this);
        if(Workspace is {} pathToLog)
        {
            if(Device!=null && PartitionIndex==null || Images.Length>1 || AllowPartial || Snapshot!=null || ResourceStreams)
                throw new ArgumentException("本地工作区要求当前版本的单个平面镜像或内置示例，不能同时启用资源分支或受限版本。");
            WorkspaceFileGuard.CheckPath(pathToLog);
        }
        Device?.Validate();
        var paths=new string[Images.Length];
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for(int i=0;i<paths.Length;i++)
        {
            string path=Images[i];
            if(string.IsNullOrWhiteSpace(path) || WindowsNames.HasDisplayControl(path) ||
                incoming && !Path.IsPathFullyQualified(path))
                throw new ArgumentException("请使用明确的本地镜像路径。");
            string full=WindowsNames.FullLocalPath(path,Images.Length>1);
            if(full.Length<3 || !char.IsAsciiLetter(full[0]) || full[1]!=':' || full[2]!='\\' ||
                full.AsSpan(2).Contains(':') || full.Length>32767)
                throw new ArgumentException("独立盘符仅接受本地文件和稀疏包。");
            full=Path.TrimEndingDirectorySeparator(full);
            if(full.Length<4 || !seen.Add(full) || full[3..].Split('\\').Any(part=>
                part.IndexOfAny(Path.GetInvalidFileNameChars())>=0 || WindowsNames.Reserved(part)))
                throw new ArgumentException("请选择不同的本地镜像文件或稀疏包。");
            paths[i]=full;
        }
        if(NativeTarget!=null || NativeBaseSha256!=null || Previous!=null || HistoryBytes!=null ||
            NativeDisk!=null || NativeExistingBytes!=null || NativeExistingDisk!=null)
            NativeVolumes.ValidateRequest(this,paths);
        if(Workspace!=null && seen.Contains(Workspace))
            throw new ArgumentException("请将本地改动文件与来源镜像分开。");
        return this with {Images=paths,CheckSpace=CheckSpace || Workspace!=null,
            ExpectedIndex=ExpectedIndex?.ToUpperInvariant(),ExpectedWorkspace=ExpectedWorkspace?.ToUpperInvariant(),
            Letter=Letter.HasValue?DriveLetters.Normalize(Letter.Value):null};
    }
}

/// <summary>Point-in-time view. A drive letter alone is never a detach capability.</summary>
public sealed record DriveStatus
{
    public required Guid SessionId {get;init;}
    public required char Letter {get;init;}
    public string Root=>Letter+@":\";
    public required int HostPid {get;init;}
    public required DateTimeOffset StartedUtc {get;init;}
    public required string SourceKind {get;init;}
    /// <summary>True for a checked local preview, false for unverified
    /// inspection, null for any other kind of drive.</summary>
    [JsonIgnore] public bool? LocalPreviewChecked=>LocalPreviewOpen.Mode(SourceKind);
    /// <summary>The selected earlier local step, or null for other drives.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? LocalPreviewGeneration {get;init;}
    public required string SourceName {get;init;}
    public required string VolumeName {get;init;}
    public required Guid ContainerId {get;init;}
    public required Guid VolumeId {get;init;}
    public required uint VolumeSerialNumber {get;init;}
    public required ulong VolumeXid {get;init;}
    public required ulong Checkpoint {get;init;}
    public required int Partition {get;init;}
    public ulong? Snapshot {get;init;}
    public long Capacity {get;init;}
    public long? FreeBytes {get;init;}
    public bool ReadOnly {get;init;}=true;
    public bool ResourceStreams {get;init;}
    public bool NeedsAttention {get;init;}
    public string Warning {get;init;}="";
    public string? WorkspaceName {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalDrive {get;init;}
    /// <summary>File and folder count from a local drive status query, if provided.</summary>
    [JsonIgnore] public int? LocalItemCount {get;init;}
    /// <summary>Logical limit reported by a local drive. A legacy host may omit it.</summary>
    [JsonIgnore] public long? LocalCapacityBytes {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public DeviceWorkspaceProof? DeviceWorkspace {get;init;}
    // A UI/negotiation hint, never authorization to skip verification.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingDefault)]
    public bool PublishedWorkspace {get;init;}
    // ContainerId / VolumeId always identify the source. A new-volume
    // session has a second, independent pair even when it is still empty.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeTargetName {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? NativeContainerId {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public Guid? NativeVolumeId {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int? NativeXid {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? NativeGeneration {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? NativeCapacityBytes {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public long? NativeFreeBytes {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeSha256 {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public NativeDiskLayout? NativeDisk {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeDiskSha256 {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? NativePreviousSha256 {get;init;}
    /// <summary>All bytes of the original image, including GPT, only for an editable copy.</summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeExistingSha256 {get;init;}
    [JsonInclude,JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    internal ReopenDisk? NativeExistingDisk {get;init;}
    // Only for a verified continuation that keeps the source UUIDs.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public int? NativeHistoryStartXid {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? NativeHistoryKey {get;init;}
    public long WorkspaceGeneration {get;init;}
    public long WorkspaceBytes {get;init;}
    /// <summary>
    /// 仅工作区正常卸载的最终回执。打开时读取的字节和后续追加字节的预期 SHA-256，
    /// 供离线完整重读时比对。空值表示没有可用指纹。
    /// </summary>
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkspaceSha256 {get;init;}
    public long RecoveredTailBytes {get;init;}
    public long? WorkspaceFreeBytes {get;init;}
    public long BytesWritten {get;init;}
    public long Writes {get;init;}
    public long BytesRead {get;init;}
    public long Reads {get;init;}
    public long Errors {get;init;}
    public long DeniedDataRequests {get;init;}
    public int OpenReadHandles {get;init;}
    public int ActiveReads {get;init;}
    public TimeSpan? LastReadAgo {get;init;}

    internal DriveStatus SampleWorkspace(MountCounters counters,WorkspaceLog log,long free,bool receipt=false)
    {
        if(ReadOnly || string.IsNullOrEmpty(WorkspaceName))throw new InvalidOperationException("本次挂载不是工作区。");
        return Sample(counters) with
        {
            WorkspaceGeneration=log.Generation,WorkspaceBytes=log.FileBytes,WorkspaceFreeBytes=free,
            WorkspaceSha256=receipt?log.Fingerprint:null,LocalItemCount=null,LocalCapacityBytes=null
        };
    }

    internal DriveStatus Sample(MountCounters counters)
    {
        var activity=counters.Activity;
        return this with {BytesRead=counters.BytesRead,Reads=counters.Reads,Errors=counters.Errors,
            BytesWritten=counters.BytesWritten,Writes=counters.Writes,
            DeniedDataRequests=counters.DeniedDataRequests,OpenReadHandles=activity.OpenReadHandles,
            ActiveReads=activity.ActiveReads,LastReadAgo=activity.LastReadAgo};
    }
}

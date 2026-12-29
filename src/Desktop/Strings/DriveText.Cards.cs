namespace Apfs.Desktop;

public static partial class DriveText
{
    internal static string Details => UiLanguage.English ? "Details" : "详细信息";
    internal static string ReadStatistics => UiLanguage.English ? "Volume and read statistics" : "卷信息与读取统计";
    internal static string ReadOnly => UiLanguage.English ? "Read-only" : "只读";
    internal static string Editable => UiLanguage.English ? "Editable" : "可编辑";
    internal static string LocalMode => UiLanguage.English ? "Local edits" : "改动保存在本机";
    internal static string ContinueVolume => UiLanguage.English ? "Continue volume" : "接续原卷";
    public static string Continue => UiLanguage.English ? "Resume" : "继续编辑";
    internal static string NewVolume => UiLanguage.English ? "New writable volume" : "可写新卷";
    internal static string LocalReadOnly => UiLanguage.English ? "Local edits · Source read-only" : "原盘只读 · 本地编辑";
    internal static string LocalChanges => UiLanguage.English ? "Local changes" : "本地改动";
    internal static string FreeSpace(object? value0) => UiLanguage.English ? $"{value0} free" : $"剩余空间 {value0}";
    internal static string DemoName => UiLanguage.English ? "Demo" : "示例盘";
    internal static string MacDisk => UiLanguage.English ? "Mac disk" : "Mac 硬盘";
    internal static string FreeOf(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0} free of {value1}" :
            $"可用 {value0} / {value1}";
    internal static string CheckpointSuffix(object? value0) =>
        UiLanguage.English ?
            $"  ·  Checkpoint {value0}" :
            $"  ·  检查点 {value0}";
    internal static string SnapshotPrefix => UiLanguage.English ? "Snapshot " : "快照 ";
    internal static string VersionPrefix => UiLanguage.English ? "Version " : "版本 ";
    internal static string InUseHint =>
        UiLanguage.English ?
            "In use. Close files and finish copying before disconnecting." :
            "正在使用。卸载前请关闭文件，等待复制完成。";
    internal static string CloseFilesHint =>
        UiLanguage.English ?
            "Finish copying and close files before disconnecting." :
            "卸载前请等复制结束，再关闭文件。";
    internal static string ReadOnlyHint =>
        UiLanguage.English ?
            "Open or copy files. The source stays read-only." :
            "可以查看和复制文件，原盘不会改变。";
    internal static string FinishHint =>
        UiLanguage.English ?
            "Close your files, then choose Disconnect and save." :
            "关闭文件后点「卸载并保存」。";
    internal static string ItemCount(int count,int limit) => UiLanguage.English ?
        $"{count:N0} of {limit:N0} items" : $"已用 {count:N0} 项，共 {limit:N0} 项";
    internal static string ItemLimit => UiLanguage.English ?
        "File and folder limit reached. Save new items on another drive." :
        "文件和文件夹数量已达上限。请将新文件存到其他盘。";
    internal static string LocalDriveHint => UiLanguage.English ?
        "Disconnect to keep editing later. Save a copy to share a standalone APFS image." :
        "断开后可继续编辑。想分享独立的 APFS 镜像，请选择另存。";
    internal static string KeepPair(string starter,string workspace) => UiLanguage.English ?
        $"Keep {starter} and {workspace} together." : $"请一起保留 {starter} 和 {workspace}。";
    internal static string LocalHint =>
        UiLanguage.English ?
            "Edits stay on this PC. The original disk remains read-only." :
            "原盘保持只读，编辑的内容只在这台电脑上可见。";
    internal static string CurrentRequests(object? value0,object? value1) =>
        UiLanguage.English ?
            $"In use · Open files {value0} · Read requests {value1}" :
            $"使用中，{value0} 个文件句柄，{value1} 个读取请求";
    internal static string Idle => UiLanguage.English ? "No current reads" : "当前未见读取请求";
    internal static string NoReads => UiLanguage.English ? "No reads yet" : "尚未收到文件读取请求";
    internal static string BytesRead(object? value0) =>
        UiLanguage.English ?
            $"   ·   {value0} read" :
            $"   ·   已读取 {value0}";
    internal static string ResourcesSuffix => UiLanguage.English ? "   ·   Resource forks" : "   ·   含资源分支";
    internal static string SaveOnDisconnect(object? value0) =>
        UiLanguage.English ?
            $"Disconnect {value0} and save an APFS image" :
            $"卸载 {value0} 并另存为 APFS 镜像";
    internal static string VerifiedCommit(object? value0) =>
        UiLanguage.English ?
            $"Verified through commit {value0:N0}" :
            $"已核对第 {value0:N0} 次提交";
    internal static string PendingChanges =>
        UiLanguage.English ?
            "Changes will be saved on the next flush or disconnect" :
            "有新改动，下次刷新文件或卸载时写入";
    internal static string SaveTo(object? value0) => UiLanguage.English ? $"Save to {value0}" : $"将保存为 {value0}";
    internal static string EditSpace(string available) => UiLanguage.English ?
        $"About {available} available for edits   ·   " : $"本机改动预计可用 {available}   ·   ";
    internal static string KeepLocal(object? value0) =>
        UiLanguage.English ?
            $"Keep the original and the local file {value0}" :
            $"请保留原件和本机的 {value0}";
    internal static string FinalizeFile(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}   ·   Disconnect to finish {value1}" :
            $"{value0}   ·   卸载后生成 {value1}";
    internal static string LocalCommit(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Commit {value0:N0}   ·   Local file {value1}" :
            $"第 {value0:N0} 次提交   ·   本地文件 {value1}";
    internal static string OperationsFailed =>
        UiLanguage.English ?
            "Some file operations failed. Keep the originals and check your copies." :
            "处理文件时遇到异常。请保留原件，核对已复制的文件。";
    internal static string ReadFailed =>
        UiLanguage.English ?
            "Some data could not be read during preview or copying. Keep the originals and check your copies." :
            "有内容未能读取，可能来自预览或复制。请保留原件，核对副本。";
    internal static string ImageSummary(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"{value0}  {value1:D}    Image size {value2}" :
            $"{value0}  {value1:D}    成品容量 {value2}";
    internal static string RetainedId => UiLanguage.English ? "Retained volume ID" : "沿用卷标识";
    internal static string NewId => UiLanguage.English ? "New volume ID" : "新卷标识";
    internal static string VolumeId(object? value0) =>
        UiLanguage.English ?
            $"Volume ID  {value0:D}" :
            $"卷标识  {value0:D}";
    internal static string BaseWorkspace(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Base  {value0}\nWorkspace  {value1}" :
            $"底本  {value0}\n工作区  {value1}";
    internal static string WorkspaceProgress(object? value0,object? value1) =>
        UiLanguage.English ?
            $"\nLocal commits {value0:N0}    APFS verified through commit {value1:N0}" :
            $"\n本地提交 {value0:N0} 次    APFS 已核对至第 {value1:N0} 次提交";
    internal static string DevicePartition(object? value0,object? value1) =>
        UiLanguage.English ?
            $"GPT partition {value0}    {value1:D}\n" :
            $"GPT 分区 {value0}    {value1:D}\n";
    internal static string IndexHash(object? value0) =>
        UiLanguage.English ?
            $"Index SHA-256  {value0}\n" :
            $"索引 SHA-256  {value0}\n";
    internal static string PartitionNumber(object? value0) =>
        UiLanguage.English ?
            $"Partition {value0}    " :
            $"分区 {value0}    ";
    internal static string VersionSummary(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Checkpoint {value0}    Volume version {value1}" :
            $"检查点 {value0}    卷版本 {value1}";
    internal static string ContainerSpace(object? value0) =>
        UiLanguage.English ?
            $"    Container free space {value0}" :
            $"    容器可用 {value0}";
    internal static string Requests(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"Reads {value0:N0}    Denied requests {value1:N0}    Errors {value2:N0}" :
            $"读取 {value0:N0} 次    数据请求被拒 {value1:N0} 次    异常 {value2:N0} 次";
    internal static string Startup(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Started {value0:yyyy-MM-dd HH:mm:ss}    Background process {value1}" :
            $"开始于 {value0:yyyy-MM-dd HH:mm:ss}    后台进程 {value1}";
    internal static string Session(object? value0) =>
        UiLanguage.English ?
            $"Drive session  {value0:D}" :
            $"挂载会话  {value0:D}";
    internal static string WorkspaceBytes(object? value0,object? value1) =>
        UiLanguage.English ?
            $"\nWritten by apps {value0}    Estimated space for edits {value1}    " :
            $"\n应用写入 {value0}    工作区预计可用 {value1}    ";
    internal static string ImageReadOnly => UiLanguage.English ? "Source image is read-only" : "原始镜像保持只读";
    internal static string PartitionReadOnly =>
        UiLanguage.English ?
            "Source APFS partition is read-only" :
            "原 APFS 分区保持只读";
    internal static string CacheNote =>
        UiLanguage.English ?
            "Counts cover requests that reached this drive. Windows can also use cached data." :
            "统计仅涵盖送达此盘符的请求，Windows 缓存可能直接返回数据。";
    internal static string OpenLetter(object? value0) =>
        UiLanguage.English ?
            $"Open {value0} in File Explorer" :
            $"在资源管理器中打开 {value0}";
    internal static string DisconnectSave => UiLanguage.English ? "Disconnect and save" : "卸载并保存";
    internal static string DisconnectSafely => UiLanguage.English ? "Disconnect safely" : "安全卸载";
    internal static string Disconnect => UiLanguage.English ? "Disconnect" : "卸载";
    internal static string DemoTitle => UiLanguage.English ? "Built-in demo" : "内置示例卷";
    internal static string DemoDescription =>
        UiLanguage.English ?
            "Try opening, copying and disconnecting without a physical disk." :
            "不需要连接硬盘。可用示例试读文件、复制文件和卸载盘符。";
    internal static string DiskPartition => UiLanguage.English ? "Disk partition" : "磁盘分区";
    internal static string DemoShort => UiLanguage.English ? "Demo" : "内置示例";
    internal static string OpenImageLabel => UiLanguage.English ? "Open image" : "已打开的镜像";
    internal static string CurrentVolume(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Current volume  ·  {value0}  ·  Version {value1}" :
            $"当前卷  ·  {value0}  ·  版本 {value1}";
    internal static string DemoVersion =>
        UiLanguage.English ?
            "The built-in demo uses the selected version. No physical disk is required." :
            "内置示例，无需连接硬盘。挂载的是当前选定的版本。";
    internal static string ReadConsent =>
        UiLanguage.English ?
            "   Windows will ask the background reader for separate read access." :
            "   后台进程需要单独确认 Windows 只读访问。";
    internal static string PartitionConsent(object? value0) =>
        UiLanguage.English ?
            $"Partition {value0:D}. Confirm read access when Windows asks." :
            $"分区 {value0:D}。启动时需要在 Windows 中确认只读访问。";
}

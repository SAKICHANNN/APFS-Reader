namespace Apfs.Desktop;

public static partial class VolumeText
{
    internal static string NoLetters => UiLanguage.English ? "No drive letter available" : "没有可用盘符";
    internal static string NoWinFsp =>
        UiLanguage.English ?
            "WinFsp is unavailable. You can still browse and copy here." :
            "未安装 WinFsp。仍可在此窗口浏览并复制。";
    internal static string MountTip =>
        UiLanguage.English ?
            "Mount this volume read-only. The default shows main file contents. Turn on separate resource forks in mount options." :
            "把整个卷挂载为只读盘。直接挂载只显示正文，可从旁边的选项启用独立资源分支。";
    internal static string DisconnectFirst =>
        UiLanguage.English ?
            "Disconnect before switching versions or volumes" :
            "请先卸载以切换卷或版本";
    internal static string SeeVersions =>
        UiLanguage.English ?
            "View other volumes, checkpoints and snapshots" :
            "查看其他卷、检查点和快照";
    internal static string Halted => UiLanguage.English ? "Stopped" : "已停读";
    internal static string DriveLabel => UiLanguage.English ? ":  ·  Read-only" : ":  ·  只读";
    internal static string PairInfo(object? value0,object? value1,object? value2,object? value3) =>
        UiLanguage.English ?
            $"Current {value0}:   {value1}\nReference {value2}:   {value3}" :
            $"当前 {value0}:   {value1}\n对照 {value2}:   {value3}";
    internal static string ReadStopped => UiLanguage.English ? "Reading stopped" : "读取已停止";
    internal static string VolumeSnapshot => UiLanguage.English ? "APFS volume snapshot" : "APFS 卷快照";
    internal static string ZeroFill =>
        UiLanguage.English ?
            "This sparse bundle contains zero-filled ranges. Check the hash of the original image." :
            "稀疏包含填零区段，建议与原始镜像的摘要核对。";
    internal static string ZeroFillDetail =>
        UiLanguage.English ?
            "A zero-filled range could be empty space or a band lost before opening." :
            "填零可能来自原本的空白，也可能来自打开前已丢失的分片。";
    internal static string DrivePair(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Current {value0}:   Reference {value1}:   " :
            $"当前 {value0}:   对照 {value1}:   ";
    internal static string Lost => UiLanguage.English ? "Source disconnected." : "来源已断开。";
    internal static string Failure =>
        UiLanguage.English ?
            "Reading stopped. See volume details for the reason." :
            "读取已停止。请查看卷详情了解原因。";
    internal static string Stop => UiLanguage.English ? "Stop reading" : "停止读取";
    internal static string StoppedMessage => UiLanguage.English ? "Reading stopped." : "读取已停止。";
    internal static string IndexOverlap(object? value0) =>
        UiLanguage.English ?
            $"Blocks overlap across versions. Streams blocked {value0:N0}. See volume details." :
            $"跨版本区段重叠，已拦截 {value0:N0} 个数据流。请查看卷详情。";
    internal static string FreeNotice(object? value0) =>
        UiLanguage.English ?
            $"The index refers to {value0:N0} blocks marked free." :
            $"索引引用的 {value0:N0} 个块标为空闲。";
    internal static string ExtraNotice(object? value0) =>
        UiLanguage.English ?
            $"Additional streams blocked {value0:N0}." :
            $"另有 {value0:N0} 个数据流已拦截。";
    internal static string DetailsHint => UiLanguage.English ? "See volume details." : "请查看卷详情。";
    internal static string BitmapNotice(object? value0) =>
        UiLanguage.English ?
            $"Allocation bitmap conflict. Streams blocked {value0:N0}. See volume details." :
            $"分配位图存在冲突，已拦截 {value0:N0} 个数据流。请查看卷详情。";
    internal static string AllocationNotice =>
        UiLanguage.English ?
            "Allocation check failed. See volume details." :
            "分配表未通过核对。请查看卷详情。";
    internal static string HistoricalNotice =>
        UiLanguage.English ?
            "Historical index. Blocks may have been reused." :
            "历史目录，区段可能已复用。";
    internal static string ReuseRisk =>
        UiLanguage.English ?
            "Older blocks may have been reused. Compare file hashes with trusted originals." :
            "历史检查点的区段可能已被复用。请核对原始文件哈希。";
    internal static string IncompleteFolders(object? value0) =>
        UiLanguage.English ?
            $"Detected {value0:N0} incomplete folders. Other folders may also be incomplete." :
            $"已定位 {value0:N0} 个有缺口的目录。未标出的目录也可能不完整。";
    internal static string IdentityHint =>
        UiLanguage.English ?
            "Filter the whole volume by Names and IDs." :
            "请在整卷筛选「名称与归属」。";
    internal static string PartialIndex(object? value0) =>
        UiLanguage.English ?
            $"Incomplete index. Files may be missing. Unreadable entries {value0:N0}." :
            $"索引不完整，可能缺少文件。本卷有 {value0:N0} 项不可直接读取。";
    internal static string OpenAs => UiLanguage.English ? "Open as" : "打开为";
    internal static string ReadOnlyRoot => UiLanguage.English ? "\\  ·  Read-only" : "\\  ·  只读";
    internal static string Source => UiLanguage.English ? "Source" : "来源";
    internal static string BackgroundTip =>
        UiLanguage.English ?
            "Background drives stay available after you close this window. A regular mount disconnects when the window closes." :
            "后台挂载可在关闭窗口后继续使用。普通只读挂载随当前窗口卸载。";
    internal static string Options => UiLanguage.English ? "Read-only mount options" : "只读挂载选项";
    internal static string Background => UiLanguage.English ? "Background mount…" : "后台挂载…";
    internal static string Mount => UiLanguage.English ? "Mount read-only" : "只读挂载";
    internal static string Confirm => UiLanguage.English ? "Confirm limited access" : "确认挂载受限目录";
    internal static string Mounting => UiLanguage.English ? "Mounting " : "正在挂载 ";
    internal static string MountChecks =>
        UiLanguage.English ?
            "Checking the drive letter, read access and the Windows read-only flag." :
            "将检查盘符占用、读取权限及 Windows 只读卷属性。";
    internal static string Mounted(object? value0) =>
        UiLanguage.English ?
            $"Mounted {value0} read-only" :
            $"已只读挂载 {value0}";
    internal static string ForkEnabled => UiLanguage.English ? "   Separate resource forks enabled" : "   独立资源分支已启用";
    internal static string ManagePair => UiLanguage.English ? "Both drives…" : "管理双盘…";
    internal static string Open => UiLanguage.English ? "Open " : "打开 ";
    internal static string DriveRoot => UiLanguage.English ? " root" : " 根目录";
    internal static string OpenDrive => UiLanguage.English ? "Open drive" : "打开盘符";
    internal static string PairHint =>
        UiLanguage.English ?
            "Manage both read-only drives side by side" :
            "管理并排挂载的两个只读盘";
    internal static string ExplorerHint =>
        UiLanguage.English ?
            "Open the drive in Explorer. A direct copy does not create a verification report." :
            "用资源管理器打开盘符根目录。直接复制不会生成本程序的核对记录。";
    internal static string FinishCopy =>
        UiLanguage.English ?
            "Finish copying in Explorer and close files on this drive first." :
            "请先结束资源管理器中正在进行的复制，并关闭使用此盘的文件。";
    internal static string FinishBoth =>
        UiLanguage.English ?
            "Both drives will disconnect together. Finish copying in Explorer and close files on both drives." :
            "两个只读盘符会一起卸载。请先结束资源管理器中的复制，并关闭两边正在使用的文件。";
    internal static string MountChanged =>
        UiLanguage.English ?
            "The mount changed. Review it again before disconnecting." :
            "挂载状态已经改变，请重新确认卸载。";
    internal static string Disconnecting => UiLanguage.English ? "Disconnecting" : "正在卸载";
    internal static string Waiting => UiLanguage.English ? "Waiting for the drive to finish reading." : "等待挂载端结束读取。";
}

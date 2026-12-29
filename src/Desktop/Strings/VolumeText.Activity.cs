namespace Apfs.Desktop;

public static partial class VolumeText
{
    internal static string ForkNote =>
        UiLanguage.English ?
            "Only uncompressed regular files can expose a separate resource fork as AFP_Resource. Copying to storage without named streams can lose that fork." :
            "只对非压缩普通文件提供可读的独立资源分支，流名为 AFP_Resource。复制到不支持命名流的位置可能丢失分支。";
    internal static string Physical => UiLanguage.English ? "Physical disk" : "物理磁盘";
    internal static string Bundle => UiLanguage.English ? "Sparse bundle" : "稀疏包";
    internal static string Sparse => UiLanguage.English ? "Sparse image" : "稀疏镜像";
    internal static string Demo => UiLanguage.English ? "Sample" : "内置示例";
    internal static string Image => UiLanguage.English ? "Disk image" : "磁盘镜像";
    internal static string ForkOn => UiLanguage.English ? "Separate resource forks enabled." : "独立资源分支已开启。";
    internal static string ForkOff =>
        UiLanguage.English ?
            "This drive exposes main file contents only. Use Verified copy to keep resource forks." :
            "本次盘符只显示文件正文。需要保留资源分支时，请使用校验复制。";
    internal static string BothForks =>
        UiLanguage.English ?
            "Expose Mac resource forks on both drives" :
            "在两个盘符上提供 Mac 资源分支";
    internal static string Forks => UiLanguage.English ? "Expose Mac resource forks on this drive" : "本次挂载提供 Mac 资源分支";
    internal static string NoData => UiLanguage.English ? "No data returned yet" : "尚未返回数据";
    internal static string JustNow => UiLanguage.English ? "Data returned just now" : "刚刚返回数据";
    internal static string Seconds(object? value0) =>
        UiLanguage.English ?
            $"Last data {value0} s ago" :
            $"上次返回数据在 {value0} 秒前";
    internal static string Minutes(object? value0) =>
        UiLanguage.English ?
            $"Last data {value0} min ago" :
            $"上次返回数据在 {value0} 分钟前";
    internal static string Hours(object? value0) =>
        UiLanguage.English ?
            $"Last data {value0:N0} h ago" :
            $"上次返回数据在 {value0:N0} 小时前";
    internal static string Activity(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"Active reads {value0:N0}  ·  About {value1:N0} open for reading  ·  {value2}" :
            $"处理中 {value0:N0} 次  ·  约 {value1:N0} 个可读句柄  ·  {value2}";
    internal static string TemporaryFolder => UiLanguage.English ? "temporary folder" : "临时文件夹";
    internal static string ReadOnlyFolder => UiLanguage.English ? "Read-only folder" : "只读文件夹";
    internal static string FolderStatus => UiLanguage.English ? "Folder activity" : "文件夹活动";
    internal static string FolderDisconnectHint => UiLanguage.English ?
        "The temporary folder will disappear. Copies you saved elsewhere will stay there." :
        "断开后，临时文件夹会消失。已经复制到其他位置的文件会保留。";
    internal static string FolderDone => UiLanguage.English ? "Folder disconnected" : "临时文件夹已断开";
    internal static string FolderResult(bool readable) => UiLanguage.English ?
        (readable ? "Folder disconnected. You can still browse here." : "Folder disconnected. Reading has stopped.") :
        (readable ? "临时文件夹已断开。仍可在此窗口浏览文件。" : "临时文件夹已断开。来源已停止读取。");
    internal static string ReadOnlyDrive => UiLanguage.English ? "Read-only drive" : "只读盘";
    internal static string ReadTotal => UiLanguage.English ? "Total read" : "累计读取量";
    internal static string ActivityLabel => UiLanguage.English ? "Activity" : "活动";
    internal static string LastDenial => UiLanguage.English ? "Last blocked read" : "最近一次拒读";
    internal static string LastError => UiLanguage.English ? "Last error" : "最近一次错误";
    internal static string Returned(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Returned {value0}  ·  Reads {value1:N0}  ·  " :
            $"已返回 {value0}  ·  {value1:N0} 次读取  ·  ";
    internal static string ErrorCounts(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Blocked {value0:N0}  ·  Errors {value1:N0}" :
            $"拒读 {value0:N0} 次  ·  异常 {value1:N0} 次";
    internal static string BlockOpen =>
        UiLanguage.English ?
            "Last block while opening main file contents." :
            "最近一次拦截发生在打开文件正文时。";
    internal static string BlockRead =>
        UiLanguage.English ?
            "Last block while reading main file contents." :
            "最近一次拦截发生在读取文件正文时。";
    internal static string BlockOpenFork =>
        UiLanguage.English ?
            "Last block while opening a resource fork." :
            "最近一次拦截发生在打开资源分支时。";
    internal static string BlockReadFork =>
        UiLanguage.English ?
            "Last block while reading a resource fork." :
            "最近一次拦截发生在读取资源分支时。";
    internal static string Current => UiLanguage.English ? "Current" : "当前版";
    internal static string VolumeVersion(object? value0) =>
        UiLanguage.English ?
            $"Volume version {value0}" :
            $"卷版本 {value0}";
    internal static string Reference => UiLanguage.English ? "Reference" : "对照版";
    internal static string CurrentPrefix => UiLanguage.English ? "Current  " : "当前版  ";
    internal static string CheckAffected =>
        UiLanguage.English ?
            "Filter the whole volume by Names and IDs to see affected paths." :
            "整卷筛选「名称与归属」可查看受影响路径。";
    internal static string ReferencePrefix => UiLanguage.English ? "Reference  " : "对照版  ";
    internal static string MacForks => UiLanguage.English ? "Mac resource forks" : "Mac 资源分支";
    internal static string Enabled => UiLanguage.English ? "On  ·  AFP_Resource" : "开启  ·  AFP_Resource";
    internal static string Off => UiLanguage.English ? "Off" : "关闭";
    internal static string ForkCopy =>
        UiLanguage.English ?
            "A direct copy saves only the main file contents. Use Verified copy to keep resource forks." :
            "直接复制只保存正文。要保留独立的资源分支，请使用「校验复制到…」。";
    internal static string Counters =>
        UiLanguage.English ?
            "Blocked requests tried to read restricted content. Errors indicate read or mount failures. Counts include previews, caching and retries. They cannot confirm a completed copy." :
            "拒读表示阻止访问受限内容，异常表示读取或挂载出错。计数按收到的请求统计，预览、缓存和重试都会影响次数。不能据此判断复制是否完成。";
    internal static string FinishInExplorer =>
        UiLanguage.English ?
            "Confirm that Explorer has finished copying and close files before disconnecting." :
            "卸载前请先在资源管理器中确认复制完成，并关闭打开的文件。";
    internal static string MountStatus => UiLanguage.English ? "Drive activity" : "挂载状态";
    internal static string DisconnectMore => UiLanguage.English ? "Disconnect…" : "卸载…";
    internal static string ReturnFolder => UiLanguage.English ? "Back to files" : "返回目录";
    internal static string FinalCounters =>
        UiLanguage.English ?
            "Blocked requests tried to read restricted content. Errors indicate read or mount failures. These counts cover this session and cannot tell you how many files were copied or whether a copy finished." :
            "拒读表示受限内容被拦截，异常表示读取或挂载出错。按本次挂载收到的请求或异常计次，不能换算成文件数，也不能证明复制完成。";
    internal static string And => UiLanguage.English ? ": and " : ": 和 ";
    internal static string NewErrors(object? value0,object? value1) =>
        UiLanguage.English ?
            $"New blocked requests {value0:N0} and errors {value1:N0} while confirming." :
            $"确认期间新增拒读 {value0:N0} 次，新增异常 {value1:N0} 次。";
    internal static string NewReads(object? value0) =>
        UiLanguage.English ?
            $"New reads while confirming {value0:N0}." :
            $"确认期间新增 {value0:N0} 次读取。";
    internal static string ActiveRisk =>
        UiLanguage.English ?
            "Disconnecting could interrupt a read. Previews and background apps may be reading files. Go back if you are unsure." :
            "卸载可能打断读取。预览和后台程序也会访问文件，如不确定请先返回。";
    internal static string DisconnectOnlyHint =>
        UiLanguage.English ?
            "Disconnecting alone leaves the browser open. To unplug the disk, close the source too, then use Safely Remove Hardware in Windows." :
            "仅卸载会保留窗口中的浏览功能。若准备拔线，请同时关闭来源，再从 Windows 安全移除设备。";
    internal static string DisconnectHint =>
        UiLanguage.English ?
            "Only this app's drive letters will be removed. Before unplugging, close the source and use Safely Remove Hardware in Windows." :
            "只会移除本程序创建的盘符。若准备拔线，请关闭当前来源，再从 Windows 安全移除设备。";
    internal static string Return => UiLanguage.English ? "Back" : "返回";
    internal static string ForceOnly => UiLanguage.English ? "Disconnect only, despite activity" : "仍然仅卸载";
    internal static string ForceClose => UiLanguage.English ? "Disconnect and close anyway" : "仍然卸载并关闭来源";
    internal static string ForceDisconnect => UiLanguage.English ? "Disconnect anyway" : "仍然卸载";
    internal static string Only => UiLanguage.English ? "Disconnect only" : "仅卸载";
    internal static string CloseSource => UiLanguage.English ? "Disconnect and close source" : "卸载并关闭来源";
    internal static string Disconnect => UiLanguage.English ? "Disconnect" : "卸载";
    internal static string DisconnectPrefix => UiLanguage.English ? "Disconnect " : "卸载 ";
    internal static string Changed => UiLanguage.English ? "Activity changed before disconnect" : "卸载前状态已变化";
    internal static string SampleWarning =>
        UiLanguage.English ?
            "These are the last available counts. Verify copied files separately." :
            "仅为本次挂载最后采样，不能据此判断复制结果。";
    internal static string LastCheck =>
        UiLanguage.English ?
            "More blocked requests or errors appeared after the last update. Check the destination. Use Verified copy for important files." :
            "上次显示计数后又记录了拒读或异常。请在目标位置核对副本，重要文件可使用校验复制。";
    internal static string BeforeAfter(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"{value0}:   Before  {value1}\n        After  {value2}" :
            $"{value0}:   卸载前  {value1}\n        卸载后  {value2}";
    internal static string FinalCounts =>
        UiLanguage.English ?
            "These are the final available counts. Disconnecting does not eject the device." :
            "以上为最后可获得的计数。断开挂载不会自动弹出设备。";
    internal static string Done => UiLanguage.English ? "Read-only drive disconnected" : "只读盘符已卸载";
    internal static string DoneBrowse =>
        UiLanguage.English ?
            "Drive disconnected. You can still browse here." :
            "只读盘符已卸载。仍可在此窗口浏览文件。";
    internal static string DoneStop =>
        UiLanguage.English ?
            "Drive disconnected. Reading has stopped." :
            "只读盘符已卸载。来源已停止读取。";
}

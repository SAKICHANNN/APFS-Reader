namespace Apfs.Desktop;

public static partial class BrowserText
{
    internal static string VolumeSearch => UiLanguage.English ? "Search volume" : "全卷搜索";
    internal static string Root => UiLanguage.English ? "Root" : "根目录";
    internal static string SearchingVolume => UiLanguage.English ? "Searching the entire volume" : "正在搜索整个卷";
    internal static string Searching => UiLanguage.English ? "Searching…" : "正在查找…";
    internal static string Reading => UiLanguage.English ? "Reading…" : "正在读取…";
    internal static string ItemCount(object? value0) => UiLanguage.English ? value0 is 1?"1 item":$"{value0:N0} items" : $"{value0:N0} 项";
    public static string EmptyFolder => UiLanguage.English ? "This folder is empty" : "此文件夹为空";
    internal static string NoResults =>
        UiLanguage.English ?
            "No matches on this volume. Check the search text and file type." :
            "整卷没有匹配项，请检查关键词和类型。";
    internal static string TryWholeVolume =>
        UiLanguage.English ?
            "No matches here. Select Volume to search other folders." :
            "本目录没有匹配项。可切换到「整卷」查找其他目录。";
    internal static string ListingFailed => UiLanguage.English ? "Could not show this list" : "未能显示列表";
    internal static string ReadingHalted => UiLanguage.English ? "Stopped reading" : "已停止读取";
    internal static string Reopen =>
        UiLanguage.English ?
            "Close the source, check the device and open it again" :
            "请关闭来源，核实设备后再重新打开";
    public static string SelectEntry => UiLanguage.English ? "Select a file or folder" : "请选择文件或文件夹";
    internal static string SelectionCount(object? value0) =>
        UiLanguage.English ?
            $"Selected {value0:N0}" :
            $"已选择 {value0:N0} 项";
    internal static string FolderCount(object? value0) =>
        UiLanguage.English ?
            value0 is 1?"   ·   1 folder":$"   ·   {value0:N0} folders" :
            $"   ·   {value0:N0} 个文件夹";
    internal static string CopyVolumeTip => UiLanguage.English ? "\nCtrl+C copies the volume path" : "\nCtrl+C 复制卷内路径";
    internal static string CopyFolderTip => UiLanguage.English ? "\nCtrl+Shift+C copies the Windows path" : "\nCtrl+Shift+C 复制 Windows 路径";
    internal static string FolderPath => UiLanguage.English ? "Copy Windows path" : "复制 Windows 路径";
    internal static string FolderPathHint => UiLanguage.English ?
        "Copy one path per line. The paths work while this folder is connected." :
        "每行复制一条路径。临时文件夹断开后，路径会失效。";
    internal static string FolderPathsCopied(int count) => UiLanguage.English ?
        $"Copied {count:N0} Windows paths. Keep the folder connected to use them." :
        $"已复制 {count:N0} 条 Windows 路径。临时文件夹断开后，路径会失效。";
    internal static string CopyDriveTip =>
        UiLanguage.English ?
            "\nCtrl+Shift+C copies the drive path" :
            "\nCtrl+Shift+C 复制盘符路径";
    internal static string ExplorerCopyTip =>
        UiLanguage.English ?
            "Explorer copies do not include a verification report" :
            "资源管理器复制不会生成核对记录";
    internal static string OpenItemHint =>
        UiLanguage.English ?
            "Double-click a folder to open it or a file to see details" :
            "双击打开文件夹或查看文件详情";
    internal static string VerifiedTree =>
        UiLanguage.English ?
            "Verified copy keeps the folder structure" :
            "校验复制将保留卷内目录结构";
    internal static string WrongDrive =>
        UiLanguage.English ?
            "This path is outside the current read-only mount." :
            "此路径不属于当前只读挂载。";
    internal static string AbsolutePath =>
        UiLanguage.English ?
            "Enter a full path starting at the drive root." :
            "请使用从盘符根目录开始的完整路径。";
    internal static string PathMissing => UiLanguage.English ? "Path not found on this volume." : "当前卷中找不到这个路径。";
    internal static string AddressNotice =>
        UiLanguage.English ?
            "Multiple items match. The full display path was used. Check the original path and object ID." :
            "路径有歧义，已按完整显示路径定位。请核对原始路径和对象编号。";
    internal static string AddressConflict =>
        UiLanguage.English ?
            "This path can refer to different items. Copy the full display path from the list, starting with a backslash. Keep the exact case." :
            "路径可能对应不同原件。请从列表复制以反斜杠开头的完整显示路径，保留大小写。";
    internal static string AddressEscaped =>
        UiLanguage.English ?
            "Escaped text is for display only. Select the item from the list." :
            "转义文字仅供查看，不能用于定位。请从列表选择项目。";
    internal static string IndexOverlap => UiLanguage.English ? "Version overlap" : "跨版本区段冲突";
    internal static string Conflict => UiLanguage.English ? "Allocation conflict" : "分配冲突";
    internal static string ExtraConflict => UiLanguage.English ? "Extra data conflict" : "附加数据冲突";
    internal static string LinkSkipped => UiLanguage.English ? "Link skipped" : "链接未跟随";
    internal static string Special => UiLanguage.English ? "Special file" : "特殊文件";
    internal static string Missing => UiLanguage.English ? "Missing record" : "记录缺失";
    internal static string Ambiguous => UiLanguage.English ? "Path conflict" : "路径冲突";
    internal static string Unreadable => UiLanguage.English ? "Unreadable" : "不可读取";
    internal static string IdentityCheck => UiLanguage.English ? "Check name" : "名称待核对";
    internal static string FolderGaps => UiLanguage.English ? "Incomplete folder" : "目录有缺口";
    internal static string OnlyFork => UiLanguage.English ? "Resource fork only" : "仅资源分支";
    internal static string HasFork => UiLanguage.English ? "Resource fork" : "含资源分支";
    internal static string DifferentLinks => UiLanguage.English ? "Link count differs" : "链接数不同";
    internal static string Aliases(object? value0) =>
        UiLanguage.English ?
            $"One object · {value0:N0} paths" :
            $"同一对象 · {value0:N0} 路径";
    internal static string Renamed => UiLanguage.English ? "Name adapted" : "已转换名称";
    internal static string Folder => UiLanguage.English ? "Folder" : "文件夹";
    internal static string HasAttributes => UiLanguage.English ? "Extra attributes" : "含扩展属性";
    internal static string ConflictInfo =>
        UiLanguage.English ?
            "Some blocks used by extra data are marked free. You can still read the main data separately." :
            "部分附加数据使用的块被标为空闲。主数据仍可单独读取。";
    internal static string ForkInfo =>
        UiLanguage.English ?
            "A resource fork is separate from the main file contents. Choose Verified copy to save it separately." :
            "独立资源分支不在文件正文内。使用「校验复制」可单独保存。";
    internal static string OriginalName => UiLanguage.English ? "Original name  " : "原名  ";
    internal static string LinkInfo =>
        UiLanguage.English ?
            "The link count differs from the number of visible paths. See Paths and identity." :
            "记录的链接数与当前可见路径数不同，详情见「路径与标识」。";
    internal static string AliasInfo =>
        UiLanguage.English ?
            "Multiple names for a file share one object. Double-click to see all visible paths." :
            "同一文件的多个名字不能当成独立副本。双击可查看所有可见路径。";
    internal static string ChildCount(object? value0) =>
        UiLanguage.English ?
            $"Items inside {value0:N0}" :
            $"{value0:N0} 个子项";
    internal static string ReadableInfo =>
        UiLanguage.English ?
            "The file layout is readable. Verify the contents separately." :
            "文件布局可读取，内容完整性需另行校验。";
    internal static string NameHint => UiLanguage.English ? "\nOriginal name  " : "\n原名  ";
    public static string CompareVersions => UiLanguage.English ? "Versions" : "版本对照";
    internal static string PathLimit =>
        UiLanguage.English ?
            "Selected path text exceeds 32 MiB. Select fewer items or save an offline index." :
            "所选路径的文本超过 32 MiB。请分批选择，或保存离线目录。";
    internal static string NeedDrive =>
        UiLanguage.English ?
            "Mount this volume read-only before copying drive paths." :
            "请先只读挂载当前卷，再复制盘符路径。";
    internal static string PathRejected =>
        UiLanguage.English ?
            "A path needs escaping or is too long for the address bar. No paths copied. Select the item in the list." :
            "所选路径含有需要转义的字符或超出地址栏长度。未复制任何路径，请从列表选择项目。";
    internal static string DrivePathRejected =>
        UiLanguage.English ?
            "Your selection includes adapted names, unreadable items or ambiguous paths. No drive paths copied." :
            "所选项目含已转换的名称、不可读项目或有歧义的路径。未复制盘符路径。";
    internal static string NeedCurrentEntry =>
        UiLanguage.English ?
            "Select a file or folder on this volume." :
            "请选择当前卷中的文件或文件夹。";
    internal static string DrivePathHint(object? value0) =>
        UiLanguage.English ?
            $"Copy paths starting with {value0}:, one per line. They expire when you disconnect the drive." :
            $"复制以 {value0}: 开头的当前卷路径，每项一行。卸载后路径将失效。";
    internal static string DriveChanged =>
        UiLanguage.English ?
            "The mount changed. No drive paths copied." :
            "挂载已变化，未复制盘符路径。";
    internal static string DrivePathsCopied(object? value0) =>
        UiLanguage.English ?
            $"Drive paths copied {value0:N0}. They expire when you disconnect the drive." :
            $"已复制 {value0:N0} 条盘符路径。卸载后路径将失效。";
    internal static string VolumePathsCopied => UiLanguage.English ? "Volume paths copied." : "卷内路径已复制。";
}

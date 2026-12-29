namespace Apfs.Desktop;

public static partial class BrowserText
{
    public static string Overview => UiLanguage.English ? "Devices" : "设备概览";
    public static string DriveManager => UiLanguage.English ? "Drives" : "盘符管理";
    public static string ManageHint =>
        UiLanguage.English ?
            "Mount a Windows drive that stays available when this window closes  Ctrl+M" :
            "在后台挂载到 Windows，关闭窗口后仍可使用  Ctrl+M";
    public static string OpenImage => UiLanguage.English ? "Open image" : "打开镜像";
    public static string ImageShortcut =>
        UiLanguage.English ?
            "Open a local APFS image  Ctrl+O" :
            "选择本地 APFS 镜像  Ctrl+O";
    public static string ReviewCopies => UiLanguage.English ? "Verify copies" : "复核副本";
    public static string ReviewHint =>
        UiLanguage.English ?
            "Check a batch of local copies or combine several batches  Ctrl+Shift+V" :
            "复核单批或合并检查多批本地副本  Ctrl+Shift+V";
    public static string RefreshTip => UiLanguage.English ? "Refresh devices  F5" : "刷新设备  F5";
    public static string Refresh => UiLanguage.English ? "Refresh devices" : "刷新设备";
    public static string Disks => UiLanguage.English ? "Disks and partitions" : "磁盘与分区";
    public static string ScanningDevices => UiLanguage.English ? "Scanning devices…" : "正在检测设备…";
    public static string Browsing => UiLanguage.English ? "Now browsing" : "正在浏览";
    public static string CloseCurrent => UiLanguage.English ? "Close source" : "关闭当前来源";
    public static string Help => UiLanguage.English ? "Help" : "使用帮助";
    public static string HelpTip => UiLanguage.English ? "Shortcuts and about  F1" : "快捷键与关于  F1";
    public static string SourceReadOnly => UiLanguage.English ? "Read-only source" : "源盘只读";
    public static string RuntimeCheck => UiLanguage.English ? "Checking WinFsp…" : "检查 WinFsp…";
    public static string ConnectImage =>
        UiLanguage.English ?
            "Connect a disk or open a local APFS image." :
            "连接磁盘或打开本地 APFS 镜像。";
    public static string UnavailableTip =>
        UiLanguage.English ?
            "See why some APFS partitions are unavailable" :
            "查看本次检测中未开放的 APFS 分区和原因";
    public static string Rescan => UiLanguage.English ? "Scan again" : "重新检测";
    public static string ScanningBadge => UiLanguage.English ? "Scanning" : "正在检测";
    public static string ApfsDisk => UiLanguage.English ? "APFS disk" : "APFS 磁盘";
    public static string ElevationHint =>
        UiLanguage.English ?
            "Windows will ask for administrator approval to read a physical disk." :
            "读取物理盘时需要 Windows 管理员确认。";
    public static string OtherSources => UiLanguage.English ? "Other sources" : "其他来源";
    public static string Index => UiLanguage.English ? "Offline index" : "离线目录";
    public static string IndexHint =>
        UiLanguage.English ?
            "Open a saved file index  Ctrl+Shift+I" :
            "打开已保存的文件目录  Ctrl+Shift+I";
    public static string OpenIndex => UiLanguage.English ? "Open offline index" : "打开离线目录";
    public static string OpenBundle => UiLanguage.English ? "Open bundle" : "打开稀疏包";
    public static string BundleShortcut =>
        UiLanguage.English ?
            "Select a .sparsebundle folder  Ctrl+Shift+O" :
            "选择一个 .sparsebundle 文件夹  Ctrl+Shift+O";
    public static string BundleHint =>
        UiLanguage.English ?
            "Open a sparse bundle image folder" :
            "打开 sparsebundle 分片镜像文件夹";
    public static string SelectImageFile => UiLanguage.English ? "Select a disk image" : "选择镜像文件";
    public static string LocalImage => UiLanguage.English ? "Disk image" : "本地镜像文件";
    public static string ImageFormats => UiLanguage.English ? "Raw, DMG or sparse image" : "原始、DMG、稀疏镜像";
    public static string OpenSample => UiLanguage.English ? "Open the sample volume" : "打开内置示例卷";
    public static string SampleVolume => UiLanguage.English ? "Sample volume" : "内置示例卷";
    public static string SampleHint => UiLanguage.English ? "Try it without a disk" : "无需接入硬盘即可挂载";
    public static string SourceSafety =>
        UiLanguage.English ?
            "The source stays read-only. Use Drives to mount in the background or save image edits separately on this PC." :
            "源盘始终只读。进入「盘符管理」可在后台挂载，或将镜像的改动单独保存在本机。";
    public static string ReadOnly => UiLanguage.English ? "Read-only" : "只读";
    public static string Volumes => UiLanguage.English ? "Volumes" : "卷与版本";
    public static string MountStatus => UiLanguage.English ? "Activity" : "挂载状态";
    public static string MountStatusHint =>
        UiLanguage.English ?
            "See read requests, resource fork settings and errors for this drive" :
            "查看本程序盘符的读请求、资源分支设置和错误";
    public static string LetterPrompt => UiLanguage.English ? "Choose a free drive letter" : "选择可用盘符";
    public static string Mount => UiLanguage.English ? "Mount" : "只读挂载";
    public static string MountHint =>
        UiLanguage.English ?
            "Mount read-only until you close this window. Use Drives to keep a drive available after closing." :
            "随当前窗口卸载。要在关闭窗口后继续使用，请进入「盘符管理」。";
    public static string MountOptions => UiLanguage.English ? "Read-only mount options" : "只读挂载选项";
    public static string MountOptionsHint =>
        UiLanguage.English ?
            "Choose a background or window-only drive and set Mac resource fork options" :
            "选择后台挂载或随窗口卸载，并设置 Mac 资源分支";
    public static string Unmount => UiLanguage.English ? "Disconnect" : "卸载";
    public static string Explorer => UiLanguage.English ? "Open in Explorer" : "在资源管理器中打开";
    public static string CloseSource => UiLanguage.English ? "Close source" : "关闭来源";
    public static string DetailsHint => UiLanguage.English ? "View details" : "查看详情";
    public static string BackShortcut => UiLanguage.English ? "Back  Alt+←" : "后退  Alt+←";
    public static string Back => UiLanguage.English ? "Back" : "后退";
    public static string ForwardShortcut => UiLanguage.English ? "Forward  Alt+→" : "前进  Alt+→";
    public static string Forward => UiLanguage.English ? "Forward" : "前进";
    public static string UpShortcut => UiLanguage.English ? "Up  Alt+↑" : "上一级  Alt+↑";
    public static string Up => UiLanguage.English ? "Up" : "上一级";
    public static string RootHint => UiLanguage.English ? "Go to volume root" : "返回卷根目录";
    public static string RootName => UiLanguage.English ? "Volume root" : "卷根目录";
    public static string PathInput => UiLanguage.English ? "Path on this volume" : "当前卷路径";
    public static string Scope => UiLanguage.English ? "Search and type filter scope" : "搜索和类型筛选范围";
    public static string ScopeHint =>
        UiLanguage.English ?
            "Folder searches only this level. Volume searches all visible folders. Press Ctrl+Shift+F for the volume." :
            "本目录只查当前层级。整卷会查找全部可见目录。Ctrl+Shift+F 查整卷";
    public static string Here => UiLanguage.English ? "Folder" : "本目录";
    public static string All => UiLanguage.English ? "Volume" : "整卷";
    public static string Query => UiLanguage.English ? "Name or path" : "名称或路径";
    public static string Search => UiLanguage.English ? "Search by name or path" : "搜索名称或路径";
    public static string SearchHint =>
        UiLanguage.English ?
            "Search here  Ctrl+F\nSearch volume  Ctrl+Shift+F" :
            "搜索当前范围  Ctrl+F\n搜索整个卷  Ctrl+Shift+F";
    public static string ClearFilters =>
        UiLanguage.English ?
            "Clear search and filters, then return to this folder" :
            "清除搜索和筛选，返回本目录";
    public static string VolumeInfo => UiLanguage.English ? "Volume details" : "卷详情";
    public static string Manifest => UiLanguage.English ? "Hash list" : "清单核对";
    public static string ManifestHint =>
        UiLanguage.English ?
            "Check files against a SHA-256 list  Ctrl+Shift+H" :
            "用已有 SHA-256 清单核对文件  Ctrl+Shift+H";
    public static string CompareCopy => UiLanguage.English ? "Compare copy" : "对照副本";
    public static string CompareLocalTip =>
        UiLanguage.English ?
            "Compare with a local file or folder  Ctrl+Shift+L" :
            "与本地文件或文件夹对照  Ctrl+Shift+L";
    public static string CompareLocal => UiLanguage.English ? "Check a local copy" : "核对普通本地副本";
    public static string CompareVersionsHint =>
        UiLanguage.English ?
            "Compare checkpoints or snapshots on this volume  Ctrl+Shift+D" :
            "对照同卷的检查点或快照  Ctrl+Shift+D";
    public static string Type => UiLanguage.English ? "Filter by type" : "筛选类型";
    public static string OpenDetails => UiLanguage.English ? "Open or view details" : "打开或查看详情";
    public static string OpenFolder => UiLanguage.English ? "Open containing folder" : "打开所在文件夹";
    public static string Reveal => UiLanguage.English ? "Show in Explorer" : "在资源管理器中定位";
    public static string GetThumbnail => UiLanguage.English ? "Extract thumbnail…" : "从当前文件提取缩略图…";
    public static string VolumePath => UiLanguage.English ? "Copy volume path" : "复制卷内路径";
    public static string DrivePath => UiLanguage.English ? "Copy drive path" : "复制盘符路径";
    public static string VerifiedCopy => UiLanguage.English ? "Verified copy to…" : "校验复制到…";
    public static string ResumeCopy => UiLanguage.English ? "Verify and resume…" : "核对并补拷…";
    public static string CompareLocalMenu => UiLanguage.English ? "Compare with local copy…" : "对照本地副本…";
    public static string CompareListMenu => UiLanguage.English ? "Check folder against hash list…" : "用清单核对此目录…";
    public static string ComputeHash => UiLanguage.English ? "Calculate SHA-256" : "计算 SHA-256";
    public static string Name => UiLanguage.English ? "Name" : "名称";
    public static string Location => UiLanguage.English ? "Folder" : "所在目录";
    public static string Size => UiLanguage.English ? "Size" : "大小";
    public static string Modified => UiLanguage.English ? "Modified" : "修改时间";
    public static string Status => UiLanguage.English ? "Status" : "状态";
    public static string DetailTip => UiLanguage.English ? "Double-click a file for details" : "双击文件查看详情";
    public static string GoToFolder =>
        UiLanguage.English ?
            "Open containing folder and select this item" :
            "转到所在目录并选中此项";
    public static string Details => UiLanguage.English ? "Details" : "详情";
    public static string CloseWindow => UiLanguage.English ? "Close window" : "关闭窗口";
    public static string CloseShortcut => UiLanguage.English ? "Close  Esc" : "关闭  Esc";
}

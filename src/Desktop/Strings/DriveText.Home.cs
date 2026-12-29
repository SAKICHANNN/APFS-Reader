namespace Apfs.Desktop;

public static partial class DriveText
{
    internal static string EditAction(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Edit {value0} locally. The source stays read-only. {value1}" :
            $"在本机编辑 {value0}，原盘只读，{value1}";
    internal static string OpenShort(object? value0) => UiLanguage.English ? $"Open {value0}:" : $"打开 {value0}:";
    internal static string OpenExplorer => UiLanguage.English ? "Open in Explorer" : "在资源管理器打开";
    internal static string RevealAction(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Open {value0} in File Explorer. {value1}" :
            $"在资源管理器打开 {value0}，{value1}";
    internal static string PendingRecovery =>
        UiLanguage.English ?
            "Finish or cancel the recovery preview first." :
            "请先完成或取消正在预览的恢复操作。";
    internal static string BrowsingHint =>
        UiLanguage.English ?
            "The source stays read-only when browsing or copying files." :
            "查看和复制文件时，原盘保持只读。";
    internal static string SourceHint =>
        UiLanguage.English ?
            "Choose a source and a drive letter, or create a writable drive above." :
            "选择来源和盘符，或在上方新建可写盘。";
    public static string Advanced => UiLanguage.English ? "Advanced" : "高级工具";
    internal static string Home => UiLanguage.English ? "Home" : "返回首页";
    internal static string Drives => UiLanguage.English ? "Drives" : "盘符管理";
    internal static string HomeTitle => UiLanguage.English ? "APFS Reader  ·  My drives" : "APFS Reader  ·  我的硬盘";
    public static string WindowTitle =>
        UiLanguage.English ?
            "Windows drives  ·  APFS Reader" :
            "Windows 盘符管理  ·  APFS Reader";
    internal static string HomeSubtitle => UiLanguage.English ? "Use Mac disks on Windows" : "在 Windows 中使用 Mac 硬盘";
    internal static string BackgroundSubtitle =>
        UiLanguage.English ?
            "Drives stay connected when you close this window." :
            "关窗后仍可使用盘符。";
    internal static string NothingOpen => UiLanguage.English ? "No open drives" : "还没有打开的磁盘";
    public static string NoDrives => UiLanguage.English ? "No background drives" : "还没有后台盘符";
    internal static string ThisPcHint =>
        UiLanguage.English ?
            "Open a drive to use its files in This PC and other apps." :
            "打开后，你可以直接从「此电脑」和其他应用访问文件。";
    public static string TryOpening =>
        UiLanguage.English ?
            "Open files directly in Explorer and Windows apps. Try the demo first." :
            "挂载后，可在资源管理器和其他 Windows 应用里直接打开文件。可以先试用内置示例卷。";
    internal static string CloseWindowHint =>
        UiLanguage.English ?
            "Closing this window keeps your drives connected. Disconnect first, then safely remove the disk in Windows." :
            "关闭窗口不会断开连接。卸载后，请在 Windows 中安全移除硬盘再拔线。";
    public static string BackgroundScope =>
        UiLanguage.English ?
            "Only background drives from this installation and Windows sign-in appear here. Manage temporary drives in their original window." :
            "这里只列出同一程序目录、当前登录会话中的后台盘符。窗口内临时挂载的盘符请在原窗口管理。";
    internal static string MyDrives => UiLanguage.English ? "My drives" : "我的磁盘";
    internal static string OpenCount(object? value0) =>
        UiLanguage.English ?
            $"Open drives  ·  {value0}" :
            $"已打开  ·  {value0}";
    internal static string BackgroundCount(object? value0) =>
        UiLanguage.English ?
            $"Background drives  ·  {value0}" :
            $"后台盘符  ·  {value0}";
    internal static string VerifiedCount(object? value0) =>
        UiLanguage.English ?
            $"Verified drives  ·  {value0}" :
            $"已核实的盘符  ·  {value0}";
    internal static string OpenAnother => UiLanguage.English ? "Open another drive" : "打开其他磁盘";
    public static string OpenMac => UiLanguage.English ? "Open a Mac disk" : "打开 Mac 硬盘";
    public static string DrivePrompt =>
        UiLanguage.English ?
            "Connect your disk and choose Find disks. Your originals stay read-only." :
            "连接硬盘后点「查找硬盘」。查看和复制文件不会改动原件。";
    public static string FindDisks => UiLanguage.English ? "Find disks" : "查找硬盘";
    internal static string FindingDisks => UiLanguage.English ? "Looking for Mac disks…" : "正在查找 Mac 硬盘…";
    internal static string LetterSuffix(object? value0) =>
        UiLanguage.English ?
            $"  ·  Windows letter {value0}:" :
            $"  ·  Windows 中显示为 {value0}:";
    internal static string DiskPartSuffix(object? value0,object? value1) =>
        UiLanguage.English ?
            $"  ·  Disk {value0}, partition {value1}" :
            $"  ·  磁盘 {value0}，分区 {value1}";
    internal static string OpenSuffix(object? value0) =>
        UiLanguage.English ?
            $"  ·  Connected at {value0}" :
            $"  ·  已连接 {value0}";
    internal static string EditSuffix(object? value0) =>
        UiLanguage.English ?
            $"  ·  Local edits on {value0}" :
            $"  ·  本机改动 {value0}";
    internal static string FindAgain => UiLanguage.English ? "Find again" : "重新查找";
    internal static string NoDisks => UiLanguage.English ? "No available disks" : "没找到可打开的硬盘";
    public static string SelectDisk => UiLanguage.English ? "Choose a disk" : "选择要打开的硬盘";
    internal static string CheckCable =>
        UiLanguage.English ?
            "Check the cable and power. Try again once Windows detects the disk." :
            "请检查数据线和硬盘电源，等 Windows 识别后再试。";
    internal static string VerifyLocation =>
        UiLanguage.English ?
            "Your disk stays read-only. If Windows asks for permission, check that the reader is in the app folder." :
            "查看和复制文件时，原盘保持只读。如果 Windows 请求许可，请确认读取助手来自本程序目录。";
    internal static string SkippedSummary(object? value0) =>
        UiLanguage.English ?
            $"Partitions that could not be opened safely · {value0}. See Browse and verify for details." :
            $"有 {value0} 个分区无法安全打开。可在「浏览与核对」中查看原因。";
    internal static string NoneFound => UiLanguage.English ? "No available disks were found." : "本次查找没有发现可打开的硬盘。";
    internal static string ChooseByCapacity =>
        UiLanguage.English ?
            "Check the name and capacity. A drive letter will be assigned automatically." :
            "请按硬盘名称和容量选择。程序会自动分配盘符。";
    internal static string ChooseImage => UiLanguage.English ? "Choose a local disk image" : "选择本机上的磁盘镜像";
    internal static string ImageTypes => (UiLanguage.English ? "APFS images" : "APFS 镜像")+
        "|*.apfs;*.img;*.raw;*.dd;*.dmg;*.sparseimage;*.bin";
    internal static string AllTypes => UiLanguage.English ? "All files|*.*" : "所有文件|*.*";
    internal static string ImageFilter => ImageTypes+"|"+AllTypes;
    internal static string ListChanged =>
        UiLanguage.English ?
            "The disk list changed. Choose Find disks again and select your disk." :
            "硬盘列表已变化。请重新查找，再选择要打开的硬盘。";
    internal static string Reselect => UiLanguage.English ? "Select the disk or image again." : "请重新选择要打开的硬盘或镜像。";
    internal static string ConnectionChanged =>
        UiLanguage.English ?
            "The connection changed. Find and select the disk again." :
            "已打开的磁盘连接发生变化。请重新查找并选择硬盘。";
    internal static string RetryLetter(object? value0) =>
        UiLanguage.English ?
            $"{value0}: could not be verified. Refresh in a moment. Keep the disk connected." :
            $"{value0}: 暂时无法核实。请稍后刷新，先不要断开硬盘。";
    internal static string RefreshDrive =>
        UiLanguage.English ?
            "The connection changed. Refresh and select the drive again." :
            "已打开的磁盘连接发生变化。请刷新并重新选择。";
    internal static string LettersRequireWinFsp =>
        UiLanguage.English ?
            "WinFsp is required for drive letters. You can still use Browse and verify." :
            "此电脑缺少 WinFsp，暂时无法分配盘符。可先用「浏览与核对」查看文件。";
    internal static string NoFreeLetters =>
        UiLanguage.English ?
            "No free letters. Disconnect a drive you no longer need." :
            "没有空闲盘符。请先卸载不再使用的磁盘。";
    internal static string OpeningFiles => UiLanguage.English ? "Opening files…" : "正在打开文件…";
    internal static string BridgeHint =>
        UiLanguage.English ?
            "If Windows asks for read access, check that Apfs.Bridge.exe is in the app folder." :
            "Windows 请求读取许可时，请确认是本程序的 Apfs.Bridge.exe。";
    internal static string LoadingDirectory =>
        UiLanguage.English ?
            "Reading the directory and preparing File Explorer…" :
            "正在读取目录，准备打开资源管理器…";
    internal static string Connecting =>
        UiLanguage.English ?
            "Connecting the disk. If prompted, check the location of Apfs.Bridge.exe." :
            "正在连接硬盘。若有权限提示，请核对 Apfs.Bridge.exe 的位置。";
    internal static string WrongReadOnly =>
        UiLanguage.English ?
            "The returned drive does not match the selected read-only connection." :
            "返回的硬盘与所选的只读连接不一致。";
    internal static string AlreadyConnected =>
        UiLanguage.English ?
            "This connection already exists. Refresh and check the drive letter." :
            "已有同名连接。请刷新并重新核对盘符。";
    internal static string LetterUnconfirmed =>
        UiLanguage.English ?
            "Could not confirm which disk is using the letter." :
            "暂时无法确认盘符对应的硬盘。";
    internal static string ExplorerPending(object? value0) =>
        UiLanguage.English ?
            $"{value0}: is connected. Open or disconnect it below. Explorer has not opened." :
            $"{value0}: 已连接，未打开资源管理器。可从下方打开或安全卸载。";
    internal static string RefreshConnected(object? value0) =>
        UiLanguage.English ?
            $"{value0}: is connected. Refresh to verify it before opening. " :
            $"已收到 {value0}: 的连接确认。未自动打开，请刷新后核对。";
    internal static string LetterReused =>
        UiLanguage.English ?
            "The drive letter now refers to a different connection. Refresh and select the disk again." :
            "这个盘符的连接已变化。请刷新并重新选择硬盘。";
    internal static string AskedExplorer(object? value0) =>
        UiLanguage.English ?
            $"Asked Explorer to open {value0}: for you. " :
            $"已请求资源管理器打开 {value0}:。";
    internal static string BrowseCopy => UiLanguage.English ? "You can browse and copy files." : "可以查看和复制文件。";
    internal static string FinishFirst =>
        UiLanguage.English ?
            "Close open files before disconnecting." :
            "请在卸载前关闭已打开的文件。";
    internal static string EditSourceChanged =>
        UiLanguage.English ?
            "The selected disk changed. Find it again and leave local files in place." :
            "所选硬盘已变化。请重新查找，不要移动本机文件。";
    internal static string EditUnavailable =>
        UiLanguage.English ?
            "The disk list changed or local editing is unavailable for this disk. Find disks again." :
            "硬盘列表已变化，或这块硬盘暂不支持本机编辑。请重新查找。";
    internal static string EditNeedsWinFsp =>
        UiLanguage.English ?
            "Install WinFsp x64 and its .NET interface before editing locally." :
            "请先安装 WinFsp x64 和配套组件，再使用本机编辑。";
    internal static string DiskInUse =>
        UiLanguage.English ?
            "This disk is already open. Close files and disconnect safely before searching again." :
            "这块硬盘已经打开。请先关闭文件并安全卸载，再重新查找。";
    internal static string LetterUnavailable =>
        UiLanguage.English ?
            "The drive letter is unavailable. Refresh the list and try again." :
            "没有可用的盘符，或原盘符已被占用。请刷新后重试。";
    internal static string ConnectedDetails(object? value0) =>
        UiLanguage.English ?
            $"Connected  ·  Read-only  ·  {value0}" :
            $"已打开  ·  只读  ·  {value0}";
    internal static string Untitled => UiLanguage.English ? "Untitled" : "未命名";
    internal static string NoLetterAvailable =>
        UiLanguage.English ?
            "No free drive letters are available." :
            "当前没有可用的空闲盘符。";
    internal static string NoWinFsp => UiLanguage.English ? "WinFsp was not detected." : "未检测到 WinFsp。";
    internal static string SeparateDrive => UiLanguage.English ? "Open separately" : "另外打开";
    internal static string PreserveDrives =>
        UiLanguage.English ?
            "Keep the drives above and use another read-only letter." :
            "使用新的只读盘符，保留上面的连接。";
    internal static string NewLetter => UiLanguage.English ? "New letter" : "分配新盘符";
    internal static string ExistingDemo =>
        UiLanguage.English ?
            "The demo is already open. Choose its letter to view the files." :
            "示例盘已经打开。选择已有盘符可以直接查看文件。";
    internal static string ExistingDisk =>
        UiLanguage.English ?
            "A disk with this name is open. Check the letter and volume before choosing." :
            "有名称相同的硬盘。请先核对盘符和卷名，再选择已有连接或另外打开。";
    internal static string ExistingImage =>
        UiLanguage.English ?
            "An image with this name is open. Check the drive or open the selected file separately." :
            "已有同名镜像。名称相同的文件可能来自不同文件夹。请选择已有盘符，或另外打开刚选的文件。";
    internal static string Open => UiLanguage.English ? "Open" : "打开";
    internal static string Unavailable => UiLanguage.English ? "Unavailable" : "不可用";
    internal static string SourceAction(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"{value0} {value1}, {value2}" :
            $"{value0} {value1}，{value2}";
    internal static string VolumeAction(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}, {value1}" :
            $"{value0}，{value1}";
    internal static string Counts(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Files {value0:N0}  ·  Folders {value1:N0}" :
            $"{value0:N0} 个文件  ·  {value1:N0} 个文件夹";
    internal static string PartitionSuffix => UiLanguage.English ? "  ·  Partition " : "  ·  分区 ";
    internal static string DuplicateName(object? value0,object? value1) =>
        UiLanguage.English ?
            $"  ·  Same name {value0} (ID ending {value1})" :
            $"  ·  同名卷 {value0}（标识末 {value1}）";
    internal static string NoVolumes =>
        UiLanguage.English ?
            "No available volumes. Check the source in Browse and verify." :
            "未找到可打开的卷。请用「浏览与核对」查看。";
    internal static string WindowChanged =>
        UiLanguage.English ?
            "The window changed. Select the disk again." :
            "窗口状态已变化。请重新选择硬盘。";
    internal static string PickVolume =>
        UiLanguage.English ?
            "Choose a volume to view. The disk stays read-only." :
            "这块磁盘分为几部分。请选择要查看的内容，原件保持只读。";
    internal static string VolumeBlocked =>
        UiLanguage.English ?
            "None of these volumes can be opened. Read the details below, then choose Cancel." :
            "这些卷暂时都无法打开。请查看下方说明，点「取消」返回。";
    internal static string CancelNote =>
        UiLanguage.English ?
            "Cancel leaves the current drives connected." :
            "取消会保留当前连接。";
    internal static string VolumeNote =>
        UiLanguage.English ?
            "Select a volume by name. Cancel leaves the drives unchanged." :
            "请按名称选择。取消后不会打开新的盘符。";
    internal static string NoEligible => UiLanguage.English ? "No available volumes." : "没有可打开的卷。";
    internal static string ConfirmSelection =>
        UiLanguage.English ?
            "Choose the volume again to confirm." :
            "还未确认要打开的卷，请重新选择。";
    internal static string ReadingVolume => UiLanguage.English ? "Reading the selected volume…" : "正在读取所选内容…";
    internal static string RecheckLetters => UiLanguage.English ? "Checking drive letters again…" : "正在重新核对盘符…";
}

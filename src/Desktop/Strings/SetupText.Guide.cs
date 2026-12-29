namespace Apfs.Desktop;

public static partial class SetupText
{
    internal static string EditLocally => UiLanguage.English ? "Edit locally" : "在本机编辑";
    internal static string MacDisk => UiLanguage.English ? "Mac disk" : "Mac 硬盘";
    internal static string LetterSuffix(object? value0) =>
        UiLanguage.English ?
            $"  ·  Windows letter {value0}:" :
            $"  ·  Windows 中显示为 {value0}:";
    internal static string LocalScope =>
        UiLanguage.English ?
            "The original disk stays read-only. Changes and deletions apply only on this PC." :
            "原硬盘只读。新建、修改和删除只在这台电脑上生效。";
    internal static string ReadDisk => UiLanguage.English ? "Read disk" : "读取磁盘";
    internal static string ReadDiskHint =>
        UiLanguage.English ?
            "Read available volume names without writing. Windows may ask for permission." :
            "只读获取可用的磁盘名称，可能需要 Windows 许可";
    internal static string EditMode => UiLanguage.English ? "Editing mode" : "编辑方式";
    internal static string TargetDisk => UiLanguage.English ? "Disk to open" : "要打开的磁盘";
    internal static string ChangeFile => UiLanguage.English ? "Local changes file" : "本机改动文件";
    internal static string Untitled => UiLanguage.English ? "Untitled disk" : "未命名磁盘";
    internal static string Counts(object? value0,object? value1) =>
        UiLanguage.English ?
            $"  ·  Files {value0:N0}  ·  Folders {value1:N0}" :
            $"  ·  {value0:N0} 个文件  ·  {value1:N0} 个文件夹";
    internal static string Item(object? value0) => UiLanguage.English ? $"Item {value0}  ·  " : $"第 {value0} 项  ·  ";
    internal static string FirstRead =>
        UiLanguage.English ?
            "Choose Read disk. Windows may ask for read access. This step only lists volumes." :
            "请点「读取磁盘」。Windows 可能请求只读许可。这一步不会开始长时间核对。";
    internal static string Identify =>
        UiLanguage.English ?
            "Choose by name and file count. If unsure, open read-only first." :
            "请按名称和文件数选择。无法辨认时请先只读查看。";
    internal static string ExplorerLetter(object? value0) =>
        UiLanguage.English ?
            $"This PC will show drive {value0}:" :
            $"将在「此电脑」中显示为 {value0}:";
    internal static string PreviousChanges => UiLanguage.English ? "Previously saved changes file" : "上次保存在电脑上的改动文件";
    internal static string SaveChanges => UiLanguage.English ? "Where to save local changes" : "改动保存在电脑的哪个位置";
    public static string PickLocation => UiLanguage.English ? "Choose location" : "选择位置";
    public static string ResumeHere => UiLanguage.English ? "Resume last edits" : "继续上次编辑";
    public static string ResumeHereHint =>
        UiLanguage.English ?
            "Use the file and receipt from this window. Review them before opening." :
            "填入本窗口上次使用的改动文件和凭证。请核对后再打开。";
    internal static string RecentChoice(bool existing) => UiLanguage.English ?
        existing?"Resume last edits or choose another changes file.":"Resume last edits or choose a location for a new file." :
        existing?"可继续上次编辑，或选择其他改动文件。":"可继续上次编辑，或选择位置新建改动文件。";
    internal static string RecentReceipt => UiLanguage.English ? "Receipt from this window" : "来自本窗口上次安全断开的凭证";
    internal static string ReviewRecent =>
        UiLanguage.English ?
            "Check the file below. The disk and saved changes will be verified again before opening." :
            "请核对下方文件。打开前会重新核对原盘和已保存的改动。";
    internal static string Reconnect =>
        UiLanguage.English ?
            "Connect the original disk. Choose the previous changes file and your latest saved device receipt. Keep other apps from changing the disk." :
            "请连接原盘，选择上次的改动文件和自己保存的最新设备凭证。不要同时在其他软件中修改原盘。";
    internal static string TwoReadsMatch =>
        UiLanguage.English ?
            "Both reads matched. The disk will be checked again before opening. Edits stay on this PC." :
            "已核对两遍，结果一致。打开前会再次检查所选硬盘，所有改动仍只保存在本机。";
    internal static string FullRead(object? value0,object? value1) =>
        UiLanguage.English ?
            $"First use reads the entire {value0} twice ({value1} in total). A large disk can take hours or more than a day." :
            $"首次要完整读取 {value0} 两遍，共读 {value1}，大容量盘可能需要数小时甚至一天以上。";
    internal static string SpaceNeeded(object? value0) =>
        UiLanguage.English ?
            $" The companion file needs about {value0}, plus space for edits. If the disk is unreliable, stop and back up first." :
            $"辅助文件约占 {value0}，改动另计。若硬盘有异常，请先备份，暂勿开始。";
    internal static string KeepDevice =>
        UiLanguage.English ?
            "I will keep the disk and local files and save a separate device receipt after disconnecting." :
            "我会保留原盘和本机文件，卸载后另存设备凭证。";
    internal static string ReadConsent =>
        UiLanguage.English ?
            "My disk is ready for a long read. I will keep it connected and unchanged." :
            "硬盘适合长时间读取。我会保持连接，期间不修改原盘。";
    internal static string OpenEdit => UiLanguage.English ? "Open and edit" : "打开并编辑";
    internal static string CheckDisk => UiLanguage.English ? "Verify disk" : "核对硬盘";
    internal static string KeepNearby =>
        UiLanguage.English ?
            "Keep the matching companion file beside the changes file. Use Advanced to choose separate locations." :
            "请将同名的辅助文件留在改动文件旁。其他位置请使用高级工具。";
    internal static string OtherDrive =>
        UiLanguage.English ?
            "Choose a local folder on another drive. A matching companion file will also be saved here." :
            "请选择另一块硬盘上的本机文件夹。这里还会保存一个同名辅助文件。";
    internal static string AlsoVerify => UiLanguage.English ? "Also verify  ·  " : "同时核对  ·  ";
    internal static string Companion => UiLanguage.English ? "Companion file  ·  " : "辅助文件  ·  ";
    internal static string NoFreeLetters =>
        UiLanguage.English ?
            "No free letters. Close this window and refresh the drive list." :
            "没有空闲盘符。请关闭本窗口，刷新后再试。";
    internal static string ReadBeforeFiles =>
        UiLanguage.English ?
            "Read the disk information before choosing local files." :
            "读取磁盘信息后再选择本机文件。";
    internal static string SelectMode => UiLanguage.English ? "Choose an editing mode." : "请选择编辑方式。";
    internal static string SelectChanges => UiLanguage.English ? "Choose the previous changes file." : "请选择上次的改动文件。";
    internal static string SelectLocation =>
        UiLanguage.English ?
            "Choose a new location on this PC." :
            "请在电脑上选择新的保存位置。";
    internal static string SelectDeviceReceipt =>
        UiLanguage.English ?
            "Choose your previous saved device receipt." :
            "请选择上次另存的设备凭证。";
    internal static string ReadOnlyDevice =>
        UiLanguage.English ?
            "The original disk stays read-only. Close files before disconnecting safely." :
            "原硬盘不会被写入。关闭文件后请安全卸载。";
    internal static string CheckWhenReady =>
        UiLanguage.English ?
            "Choose Verify disk when ready. You can cancel the read." :
            "准备好后点「核对硬盘」。可随时取消读取。";
    internal static string ConfirmDevice =>
        UiLanguage.English ?
            "Check the disk and local folder, then select the confirmation box." :
            "请核对所选硬盘和本机位置，再勾选确认。";
    internal static string DeviceChanged =>
        UiLanguage.English ?
            "The disk or file location changed. Select it again." :
            "磁盘或文件位置已变化，请重新选择。";
    internal static string RecheckDevice =>
        UiLanguage.English ?
            "Verify the disk and local files again." :
            "请重新核对硬盘和本机文件。";
    internal static string UnknownLocation =>
        UiLanguage.English ?
            "Could not verify the local destination." :
            "无法核对本机保存位置。";
    internal static string LocationChanged =>
        UiLanguage.English ?
            "The destination changed. No read was started." :
            "保存位置已变化，未开始读取。";
    internal static string WrongDisk =>
        UiLanguage.English ?
            "The result differs from the selected disk. Keep the original and do not start editing." :
            "核对结果与所选磁盘不符。请保留原件，暂勿编辑。";
    internal static string NotOpened =>
        UiLanguage.English ?
            "Companion file saved without opening a drive. Keep the file and resume from Advanced." :
            "辅助文件已经保存，未打开盘符。请保留文件，可从高级工具继续。";
}

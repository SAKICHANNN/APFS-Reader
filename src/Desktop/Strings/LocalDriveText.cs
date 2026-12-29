using Apfs.Reader;

namespace Apfs.Desktop;

public static class LocalDriveText
{
    static bool En=>UiLanguage.English;
    internal static string Resume=>En?"Resume a local drive":"继续编辑本地盘";
    internal static string Intro(bool resume)=>resume?
        (En?"Open the saved files in File Explorer. Your changes stay on this PC.":
            "在资源管理器中继续编辑，改动保存在这台电脑上。"):
        (En?"Use a drive letter in Windows apps. Save a separate APFS image when you want to share it.":
            "像普通盘符一样在 Windows 中编辑。需要分享时，可另存为独立的 APFS 镜像。");
    internal static string PickTitle(bool resume)=>resume?
        (En?"Choose the workspace":"选择改动文件"):(En?"Save a new local drive":"保存新的本地盘");
    internal static string Pick(bool resume)=>resume?(En?"Choose file":"选择文件"):SetupText.PickLocation;
    internal static string Destination(bool resume)=>resume?(En?"Workspace":"改动文件"):(En?"Save on this PC":"本机保存位置");
    internal static string PathHint(bool resume)=>resume?
        (En?"Choose the .apfswork file. Keep the matching starter beside it.":"请选择 .apfswork 文件。配套的起始镜像需保留在同一文件夹。"):
        (En?"Choose a new name on a local NTFS drive. Two files will be created.":
            "在本机 NTFS 磁盘选择一个新名称。程序会创建两个文件。");
    internal static string Filter=>En?"Local drive (*.apfswork)|*.apfswork":"本地盘 (*.apfswork)|*.apfswork";
    internal static string RecordFilter=>En?"Workspace check (*.apfscheck)|*.apfscheck":"核对记录 (*.apfscheck)|*.apfscheck";
    public static string CheckTitle=>En?"Last saved check":"上次保存的核对记录";
    public static string ChooseCheck=>En?"Choose check":"选择记录";
    internal static string CheckHint=>En?
        "Choose the .apfscheck file saved when you last disconnected. The drive stays closed if the check fails.":
        "选择上次断开时保存的 .apfscheck 文件。核对不通过时不会接入盘符。";
    internal static string Known=>En?"Using the latest check from this window.":"将使用本窗口最近一次保存的核对记录。";
    internal static string CheckSelected(string name)=>En?$"Selected {name}. The files will be checked before opening.":
        $"已选择 {name}，打开前会核对文件。";
    internal static string Open=>En?"Check and open":"核对并打开";
    internal static string Alternative(bool resume)=>resume?
        (En?"Resume a saved APFS image…":"继续编辑已有的 APFS 镜像…"):
        (En?"Create a fixed-size APFS image instead…":"改用固定容量的 APFS 镜像…");
    public static string Pair=>En?"Keep these files together":"这两个文件需一起保留";
    public static string Limit=>En?
        $"Up to {DriveSpace.Format(LocalDrives.CapacityBytes)} for {LocalDrives.MaxEntries:N0} files and folders. Available space depends on this PC and earlier edits.":
        $"文件和文件夹合计最多 {LocalDrives.MaxEntries:N0} 项，容量上限 {DriveSpace.Format(LocalDrives.CapacityBytes)}。可用空间取决于电脑余量和历次改动。";
    public static string Confirm=>En?"I’ll keep both files and save the latest check when I disconnect.":
        "我会一起保留两个文件，并在断开后保存最新核对记录。";
    internal static string PathProblem=>En?"Choose an absolute local path ending in .apfswork.":"请选择以 .apfswork 结尾的本机完整路径。";
    internal static string Creating=>En?"Creating and checking both files…":"正在创建并核对两个文件…";
    internal static string Opening=>En?"Checking the workspace before opening it in File Explorer…":"正在核对改动文件，完成后会在资源管理器中打开…";
    internal static string Finish=>En?
        "Close files before disconnecting, then save the new check to resume later.":
        "用完后请关闭文件并断开盘符，保存新的核对记录以便下次继续。";
    internal static string Checking=>En?"Checking the location…":"正在核对保存位置…";
    internal static string Reading=>En?"Reading the saved check…":"正在读取核对记录…";
    internal static string Problem=>En?"Choose a different location or name. Both files need unused names and room to grow.":
        "请另选位置或文件名。两个文件都需要未占用的名称和足够的空间。";
    internal static string CheckProblem=>En?"Couldn’t read the saved check. Choose the original .apfscheck file.":
        "无法读取核对记录，请重新选择上次保存的 .apfscheck 文件。";
}

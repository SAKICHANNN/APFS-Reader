namespace Apfs.Desktop;

public static partial class DriveText
{
    public static string EditCopy=>UiLanguage.English?"Edit a copy":"编辑副本";
    public static string CopyTitle=>UiLanguage.English?"Edit an APFS copy":"编辑 APFS 副本";
    public static string CopyIntro=>UiLanguage.English?
        "Experimental drive in File Explorer. Your original stays read-only.":
        "实验功能。在资源管理器中编辑副本，原镜像始终只读。";
    public static string CopySource=>UiLanguage.English?"Original image":"原镜像";
    public static string CopySourceHint=>UiLanguage.English?"Choose a flat .apfs file":"请选择 .apfs 平面镜像";
    public static string CopyTarget=>UiLanguage.English?"Save the edited copy as":"副本保存到";
    public static string CopyTargetHint=>UiLanguage.English?"New filename on local NTFS":"本机 NTFS 磁盘上的新文件名";
    public static string PickOriginal=>UiLanguage.English?"Choose file":"选择文件";
    public static string PickCopy=>UiLanguage.English?"Choose location":"选择位置";
    public static string CopyLimits=>UiLanguage.English?
        "Single-volume images from 4 MiB to 64 GiB. Above 512 MiB, use an uncompressed, unencrypted NTFS folder. Some files stay read-only.":
        "支持部分 4 MiB 至 64 GiB 的单卷镜像。超过 512 MiB 时，请选择未压缩、未加密的 NTFS 文件夹。部分文件仍为只读。";
    public static string CopyPrivacy=>UiLanguage.English?
        "Open one version at a time. Both images share the same volume ID and may contain deleted files.":
        "新旧镜像共用卷标识，请勿同时打开。副本可能包含已删除的文件。";
    public static string CopyFinish=>UiLanguage.English?
        "Close your files and choose Disconnect and save to finish. Keep the original and the .apfswork file for recovery.":
        "关闭文件后，请用「卸载并保存」完成保存。保留原镜像和 .apfswork 文件以便恢复。";
    public static string CopyStart=>UiLanguage.English?"Open copy":"打开副本";
    public static string CopyHere=>UiLanguage.English?"Free space needed on PC":"本机至少需要";
    public static string CopyRoom=>UiLanguage.English?"Estimated space for edits":"预计可写入";
    public static string CopyReady=>UiLanguage.English?"Image checked":"已核对镜像";
    public static string CopyLetter=>UiLanguage.English?"Drive letter":"盘符";
    public static string CopyChecking=>UiLanguage.English?
        "Checking the original and where to save the copy…":"正在核对原镜像和副本保存位置…";
    internal static string CopyScan(int percent,string read,string total)=>UiLanguage.English?
        $"Checking original   {percent}%   ·   {read} / {total}":
        $"正在核对原镜像   {percent}%   ·   {read} / {total}";
    internal static string CopyDestination=>UiLanguage.English?
        "Checking the save location…":"正在核对保存位置…";
    internal static string CopyTransfer(string size)=>UiLanguage.English?
        $"Another drive may need {size} free for this copy.":
        $"把副本移到其他位置时，可能需要 {size} 可用空间。";
    internal static string CopyBusy=>UiLanguage.English?
        "This volume is already open. Disconnect it before opening another copy.":
        "这个卷已有打开的版本。请先断开已有版本，再打开副本。";
    internal static string CopyChanged=>UiLanguage.English?
        "The image differs from the version saved in this window. Please check the file.":
        "这份镜像和本窗口保存的版本不一致，请核对所选文件。";
    internal static string CopyUnavailable=>UiLanguage.English?
        "This image cannot be edited safely. Try opening it read-only.":
        "目前无法安全编辑这份镜像。可以尝试以只读方式打开。";
    internal static string CopySuffix=>UiLanguage.English?" - edited.apfs":" - 副本.apfs";
    internal static string CopyMode=>UiLanguage.English?"Editable copy":"可编辑副本";
    internal static string CopyKeep=>UiLanguage.English?
        "Keep the original and the changes file. Open only one copy at a time. ":
        "请保留原件和改动文件。新旧镜像请勿同时打开。";
}

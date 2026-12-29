namespace Apfs.Desktop;

public static partial class VolumeText
{
    public static string AsFolder=>UiLanguage.English ? "Open as folder" : "以文件夹打开";
    public static string AsFolderHint=>UiLanguage.English ?
        "Open the whole volume as a read-only folder in File Explorer without using a drive letter." :
        "在资源管理器中把整个卷打开为只读文件夹，不占用盘符。";
    internal static string AsFolderShort=>UiLanguage.English ? "As folder" : "文件夹";
    internal static string FolderVolume=>UiLanguage.English ? "Volume" : "卷";
    internal static string FolderCopy=>UiLanguage.English ?
        "Copy files to your PC from File Explorer. This read-only folder uses no drive letter." :
        "在资源管理器中浏览整个卷，像平时一样把文件复制到电脑。这是只读文件夹，不占用盘符。";
    internal static string FolderLifetime=>UiLanguage.English ?
        "Keep this window open while copying. The folder disappears when you disconnect or close the source. Saved copies stay on your PC." :
        "复制完成前请保持这个窗口打开。卸载或关闭来源后，临时文件夹会消失，已复制到其他位置的文件会保留。";
    internal static string FolderAdvanced=>UiLanguage.English ? "Mac file options" : "Mac 文件选项";
    internal static string FolderForks=>UiLanguage.English ? "Include separate Mac resource forks" : "提供独立的 Mac 资源分支";
    internal static string FolderProceed=>UiLanguage.English ? "Open in Explorer" : "在资源管理器中打开";
    internal static string FolderOpening=>UiLanguage.English ? "Opening folder" : "正在打开文件夹";
    internal static string FolderChecking=>UiLanguage.English ?
        "Checking that the folder opens this volume read-only." : "正在确认这个文件夹指向所选卷，并且只允许读取。";
    internal static string FolderOpened=>UiLanguage.English ?
        "Read-only folder connected. Keep this window open while copying." : "只读文件夹已连接。复制时请保持此窗口打开。";
    internal static string FolderOpenRetry=>UiLanguage.English ?
        "The folder is connected. Choose Open folder to try Explorer again." :
        "文件夹已连接。请点击「打开文件夹」重试。";
    internal static string FolderLabel=>UiLanguage.English ? "Folder" : "临时文件夹";
    internal static string OpenFolder=>UiLanguage.English ? "Open folder" : "打开文件夹";
    internal static string FolderExplorerHint=>UiLanguage.English ?
        "Reopen this read-only folder in File Explorer." : "在资源管理器中再次打开这个只读文件夹。";
}

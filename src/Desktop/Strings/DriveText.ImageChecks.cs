namespace Apfs.Desktop;

public static partial class DriveText
{
    internal static string CheckOffer=>UiLanguage.English?
        "Save a check to recognize this version next time. Keep it separately from your image and workspace.":
        "下次可用核对记录确认这是同一版本。请将记录与原镜像、工作区分开保管。";
    internal static string CheckKept=>UiLanguage.English?
        "Check saved and read back. Keep the original image and workspace too.":
        "核对记录已保存并回读。请同时保留原镜像和工作区。";
    internal static string SaveCheck=>UiLanguage.English?"Save check":"保存核对记录";
    internal static string CheckFilter=>UiLanguage.English?"Image workspace check|*.apfscheck":"镜像工作区核对记录|*.apfscheck";
    internal static string SaveCheckTitle=>UiLanguage.English?
        "Save the check in a separate, trusted folder":"请将核对记录另存到可信的独立文件夹";
    internal static string OpenCheckTitle=>UiLanguage.English?
        "Choose the last check you saved for this workspace":"选择上次为此工作区保存的核对记录";
    internal static string SavingCheck=>UiLanguage.English?"Saving and verifying the check…":"正在保存并回读核对记录…";
    internal static string UseCheck=>UiLanguage.English?"Use saved check":"使用核对记录";
    internal static string ChangeCheck=>UiLanguage.English?"Choose another check":"更换核对记录";
    internal static string CheckLabel(string name)=>UiLanguage.English?$"Selected check  ·  {name}   ":$"已选记录  ·  {name}   ";
    internal static string ReadingCheck=>UiLanguage.English?"Reading your saved check…":"正在读取核对记录…";
    public static string CheckTip=>UiLanguage.English?
        "Choose your last saved .apfscheck file to check the whole workspace before editing.":
        "选择上次保存的 .apfscheck 记录，编辑前将核对整个工作区。";
}

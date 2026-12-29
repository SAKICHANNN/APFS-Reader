namespace Apfs.Desktop;

public static partial class BrowserText
{
    internal static string InvalidSelection=>UiLanguage.English ?
        "The path is too long or ambiguous. Choose another item to show in Explorer." :
        "路径过长或名称有歧义，无法在资源管理器中定位。";
    internal static string SingleReveal=>UiLanguage.English ?
        "Select one file or folder on this volume." : "请只选择当前卷中的一个文件或文件夹。";
    internal static string MountReveal=>UiLanguage.English ?
        "Mount this volume read-only to show files in Explorer." : "请先只读挂载当前卷，再到资源管理器中定位。";
    internal static string ReviewReveal=>UiLanguage.English ?
        "Explorer cannot select links, restricted items, uncertain names or long paths. You can still view details here." :
        "名称待核对、链接、受限项目或过长路径无法定位。可在本程序中查看详情。";
    internal static string RevealHint(char? letter)=>letter is char c ?
        (UiLanguage.English ? $"Select this item on {c}: without opening it." : $"在 {c}: 中选中此项，不打开文件。") :
        (UiLanguage.English ? "Select this item in the temporary folder without opening it." : "在临时文件夹中选中此项，不打开文件。");
    internal static string Revealing=>UiLanguage.English ?
        "Finding the item. Press Esc to cancel." : "正在定位，按 Esc 取消。";
    internal static string RevealCanceled=>UiLanguage.English ?
        "Stopped waiting. Windows may still select the item." : "已停止等待。已交给 Windows 的定位请求可能仍会完成。";
    internal static string RevealBusy=>UiLanguage.English ?
        "Windows is still finding the previous item. Try again shortly." : "系统仍在处理上一项，请稍后重试。";
    internal static string RevealCheck=>UiLanguage.English ?
        "Checking the mount and selection. Press Esc to cancel." : "正在核实挂载和所选项目，按 Esc 取消。";
    internal static string RevealPrepare=>UiLanguage.English ?
        "Preparing the path for Explorer. Press Esc to cancel." : "正在准备资源管理器路径，按 Esc 取消。";
    internal static string RevealWait=>UiLanguage.English ?
        "Waiting for Explorer. Press Esc to stop waiting." : "正在等待资源管理器，按 Esc 停止等待。";
}

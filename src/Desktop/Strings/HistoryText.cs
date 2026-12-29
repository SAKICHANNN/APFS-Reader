namespace Apfs.Desktop;

public static class HistoryText
{
    static string Pick(string en,string zh)=>UiLanguage.English?en:zh;
    public static string Title=>Pick("Earlier versions","早期版本");
    public static string Hint=>Pick("Find earlier edits in a closed workspace. The original stays in place.",
        "查看已关闭工作区的早期版本，原文件保持不变。");
    public static string LocalHint=>Pick("Choose the latest saved check to browse earlier versions.",
        "选择最近保存的核对记录后，即可浏览早期版本。");
    public static string OtherIndex=>Pick(
        "Use the original .apfsidx if the changes file has another name or is in another folder. Choose its receipt again.",
        "改动文件改名或移动后，可选择原来的 .apfsidx 索引。随后请重新选择凭证。");
    public static string ReadDisk=>Pick("Check disk","检查磁盘");
    public static string DeviceIntro=>Pick(
        "Find an earlier step in the edits saved on this PC. The Mac disk stays read-only. Windows may ask for permission to check it.",
        "从这台电脑保存的编辑记录中找回早期版本。原盘保持只读。检查时 Windows 可能会请求许可。");
    public static string DeviceKeep=>Pick(
        "Changing steps or saving checks the disk again. Keep the disk, index, changes file and original receipt.",
        "切换步骤或另存时会重新检查磁盘。请保留原盘、索引、改动文件和原凭证。");
    public static string DeviceVerify=>Pick("Checking the disk and saved edits…","正在核对磁盘和已保存的编辑…");
    public static string DeviceFailure=>Pick(
        "Couldn’t check the earlier version. Keep the disk connected. Check the details before trying again.",
        "无法核对早期版本。请保持磁盘连接，查看详细原因后再试。");
    public static string DeviceSaved=>Pick(
        "Your current edits are unchanged. Choose this copy to review it with the same disk and index. The original receipt belongs to the original changes file.",
        "当前编辑保持不变。选用副本后可搭配原盘和原索引核对文件。原凭证只对应原改动文件。");
    public static string KeptSelection=>Pick(
        "The copy was saved. The original changes file is still selected. Keep the copy’s verification details.",
        "副本已保存。当前仍选中原改动文件，请保留副本的校验信息。");
    public static string ConfirmCopy=>Pick(
        "You’re opening an earlier copy. Check the files in Explorer. Further edits stay in this copy on your PC.",
        "即将打开早期副本。请在资源管理器中核对文件，后续编辑只保存在电脑上的这份副本里。");
    public static string ChooseCopy=>Pick("Choose this copy","选用此副本");
    public static string Index=>Pick("Disk index","磁盘索引");
    public static string Volume=>Pick("Volume","卷");
    public static string OpenReadOnly=>Pick("Open read-only","只读打开");
    public static string InExplorer=>Pick("Opens in File Explorer","将在资源管理器中打开");
    public static string CheckFiles=>Pick("An app can save a document in several steps. Check the file before using it.",
        "一次保存可能包含多个步骤。使用文件前，请先检查内容是否完整。");
    public static string LocalCopy=>Pick("Copy the files you need to another folder. The current drive stays unchanged.",
        "将需要的文件复制到其他位置。当前版本保持不变。");
    public static string Version(long step)=>Pick($"Earlier version · Step {step:N0}",$"早期版本 · 第 {step:N0} 步");
    public static string Earlier=>Pick("Older","更早");
    public static string Later=>Pick("Newer","较新");
    public static string Jump=>Pick("Go to a step","跳到指定步骤");
    public static string Look=>Pick("Show","查看");
    public static string Step=>Pick("Step number","步骤编号");
    public static string AboutSteps=>Pick("One app save can take several steps. Check the files in the copy before using them.",
        "一次保存可能包含多个步骤。使用副本前，请先打开文件检查内容。");
    public static string Details=>Pick("File paths and verification","文件路径和校验信息");
    public static string Keep=>Pick("Save a separate copy. Keep the original image and workspace.",
        "另存一份副本。请保留原镜像和工作区。");
    public static string Save=>Pick("Save a copy…","另存副本…");
    public static string SaveTitle=>Pick("Save this version under a new name","用新文件名保存此版本");
    public static string Close=>Pick("Close","关闭");
    public static string Cancel=>Pick("Cancel","取消");
    public static string Saved=>Pick("Copy verified","副本已核对");
    public static string UseCopy=>Pick("Open the new workspace with the same image to check the files.",
        "请搭配原镜像打开新工作区，检查其中的文件。");
    public static string SavedAt=>Pick("Saved copy","已保存副本");
    public static string ViewName=>Pick("Selected version","选中版本");
    public static string Verify=>Pick("Checking the image and workspace…","正在核对镜像和工作区…");
    public static string Starting=>Pick("Checking the original and saving the copy…","正在复核原件并另存副本…");
    public static string Stopping=>Pick("Stopping safely…","正在安全停止…");
    public static string Retry=>Pick("Check again","重新检查");
    public static string Changed=>Pick("The source has changed. Close this window and check the original.",
        "来源已变化，请关闭此窗口并检查原文件。");
    public static string Interrupted=>Pick("A write was interrupted. Use workspace recovery first.",
        "检测到写入中断，请先使用工作区恢复功能。");
    public static string None=>Pick("There are no earlier steps in this workspace.",
        "这个工作区还没有更早的记录。");
    public static string Failed=>Pick("Couldn’t check this version. Confirm the image matches and the workspace is closed.",
        "无法核对此版本。请确认原镜像匹配，且工作区已关闭。");
    public static string NotSaved=>Pick("Copy not confirmed. Use a new name and leave any .partial file alone.",
        "未能确认副本。请换个新文件名，不要使用 .partial 文件。");
    public static string Cancelled=>Pick("Check cancelled. Your original is unchanged.","已取消检查，原件未更改。");
    public static string CopyCancelled=>Pick("Save cancelled. Keep the originals and ignore any .partial file.",
        "已取消另存。请保留原件，不要使用 .partial 文件。");
    public static string NoExamples=>Pick("No earlier names to highlight. Later steps may have added files.",
        "没有需要特别显示的旧名称。后续步骤可能只添加了新文件。");
    public static string Folder=>Pick("Folder","文件夹");
    public static string Image=>Pick("Image","镜像");
    public static string Workspace=>Pick("Workspace","工作区");
    public static string Copy=>Pick("Copy","副本");
    public static string Reason=>Pick("Details","详细原因");
    public static string EarlierTitle(long back)=>back==1?Pick("Before the last change","上一次更改之前"):
        Pick($"{back:N0} changes ago",$"{back:N0} 次更改之前");
    public static string Range(long now,long last)=>Pick($"Step {now:N0} of {last:N0}",$"第 {now:N0} 步，共 {last:N0} 步");
    public static string Choose(long max)=>Pick($"Enter a step from 1 to {max:N0}.",$"请输入 1 到 {max:N0} 的步骤编号。");
    public static string Name(long n)=>Pick($"Earlier version {n}.apfswork",$"早期版本 {n}.apfswork");
    public static string Saving(string size)=>Pick($"Workspace copy  ·  {size}",$"工作区副本  ·  {size}");
    public static string Examples(int n)=>n switch
    {
        0=>NoExamples,
        1=>Pick("One item changed later","1 项后来发生了变化"),
        <=3=>Pick($"{n} items changed later",$"{n} 项后来发生了变化"),
        _=>Pick($"{n:N0} items changed later · Showing 3",$"后来有 {n:N0} 项发生变化，下面显示 3 项")
    };
}

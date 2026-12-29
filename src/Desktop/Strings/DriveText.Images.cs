using Apfs.Reader;

namespace Apfs.Desktop;

public static partial class DriveText
{
    internal static string ImageReceipt(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"{value0:HH:mm:ss}  ·  Image  ·  {value1}  ·  Checkpoint {value2}" :
            $"{value0:HH:mm:ss}  ·  镜像  ·  {value1}  ·  检查点 {value2}";
    internal static string ReceiptCount(object? value0) =>
        UiLanguage.English ?
            $"Saved receipts  ·  {value0}   Save copies before closing" :
            $"保存回执  ·  {value0} 条   关闭窗口前请另行保存";
    internal static string SavedPrefix => UiLanguage.English ? "Saved  ·  " : "已保存  ·  ";
    internal static string ReceiptInstructions =>
        UiLanguage.English ?
            "Receipt saved. Next time choose Resume drive, then select the disk image and its receipt." :
            "凭证已另存。下次点「继续编辑本机盘」，选择磁盘文件和对应凭证。";
    internal static string ReceiptNeeded =>
        UiLanguage.English ?
            "You will need the receipt to edit again. Save it in a trusted location separate from the image before closing." :
            "下次编辑需要凭证。请在关闭窗口前把它另存到可信的位置，与磁盘文件分开保管。";
    internal static string SaveCopy => UiLanguage.English ? "Save another copy" : "再存一份凭证";
    public static string SaveEditReceipt => UiLanguage.English ? "Save edit receipt" : "保存编辑凭证";
    internal static string ReceiptDetails(object? value0) =>
        UiLanguage.English ?
            $"Details and saved receipts  ·  {value0}" :
            $"详细信息和其他保存记录  ·  {value0} 条";
    internal static string ImageReceiptMissing =>
        UiLanguage.English ?
            "The final image receipt is incomplete. Keep the source and workspace." :
            "没有完整的镜像卸载回执。请保留来源和工作区。";
    internal static string ReceiptFilter =>
        UiLanguage.English ?
            "APFS image receipt|*.apfsreceipt" :
            "APFS 镜像回执|*.apfsreceipt";
    internal static string ChooseReceiptPath =>
        UiLanguage.English ?
            "Save the edit receipt separately from the disk image" :
            "保存编辑凭证，请与磁盘文件分开保管";
    internal static string TrustedReceiptPath =>
        UiLanguage.English ?
            "Save to a trusted local NTFS location separate from the image" :
            "另存到可信的本机 NTFS 位置，请与镜像分开保管";
    internal static string ReceiptChanged =>
        UiLanguage.English ?
            "The receipt changed. Select it again." :
            "所选回执已变化，请重新选择。";
    internal static string SavingEditReceipt =>
        UiLanguage.English ?
            "Saving and checking the edit receipt…" :
            "正在保存和核对编辑凭证…";
    internal static string SavingImageReceipt =>
        UiLanguage.English ?
            "Saving the image receipt and checking the saved copy…" :
            "正在另存并回读核对镜像回执…";
    internal static string EditReceiptSaved =>
        UiLanguage.English ?
            "Edit receipt saved and verified. Keep it safe." :
            "编辑凭证已另存并核对。请妥善保管。";
    internal static string ImageReceiptSaved(object? value0) =>
        UiLanguage.English ?
            $"Receipt for checkpoint {value0} saved. Choose the image and select Load receipt next time." :
            $"已另存第 {value0} 个检查点的回执。继续编辑时选择镜像，再点「载入回执」。";
    internal static string EditRequiresRuntime =>
        UiLanguage.English ?
            "Install WinFsp x64 with its .NET interface before opening an editable drive." :
            "请先安装 WinFsp x64 及配套组件，再打开可编辑的磁盘。";
    internal static string CreateRequiresRuntime =>
        UiLanguage.English ?
            "Install WinFsp x64 with its .NET interface before creating a drive." :
            "请先安装 WinFsp x64 及配套组件，再新建磁盘。";
    internal static string OpeningPass(char letter,NativePreparationStep step,int percent)
    {
        string action=(step,UiLanguage.English) switch
        {
            (NativePreparationStep.WritingStarter,true) => "Creating the empty drive",
            (NativePreparationStep.WritingStarter,false) => "正在创建空白磁盘",
            (NativePreparationStep.ReadingStarter,true) => "Checking the empty drive",
            (NativePreparationStep.ReadingStarter,false) => "正在回读空白磁盘",
            (NativePreparationStep.CheckingSource,true) => "Checking the source",
            (NativePreparationStep.CheckingSource,false) => "正在核对来源",
            (NativePreparationStep.CheckingLayout,true) => "Checking the drive layout",
            (NativePreparationStep.CheckingLayout,false) => "正在检查磁盘布局",
            (NativePreparationStep.RecheckingLayout,true) => "Rechecking the drive layout",
            (NativePreparationStep.RecheckingLayout,false) => "正在复核磁盘布局",
            (NativePreparationStep.CheckingWorkspace,true) => "Checking the workspace",
            (NativePreparationStep.CheckingWorkspace,false) => "正在核对工作区",
            (NativePreparationStep.WritingImage,true) => "Writing the new copy",
            (NativePreparationStep.WritingImage,false) => "正在写入新副本",
            (NativePreparationStep.ReadingImage,true) => "Reading back the new copy",
            (NativePreparationStep.ReadingImage,false) => "正在回读新副本",
            (NativePreparationStep.ComparingImage,true) => "Comparing the copy with the source",
            (NativePreparationStep.ComparingImage,false) => "正在比对新副本和来源",
            (NativePreparationStep.CheckingPartitionIndex,true) => "Reading the disk index",
            (NativePreparationStep.CheckingPartitionIndex,false) => "正在读取硬盘索引",
            (NativePreparationStep.CheckingEdits,true) => "Reading local changes",
            (NativePreparationStep.CheckingEdits,false) => "正在读取本机改动",
            (NativePreparationStep.RecheckingEdits,true) => "Reading local changes again",
            (NativePreparationStep.RecheckingEdits,false) => "正在再次读取本机改动",
            _ => UiLanguage.English?"Preparing the drive":"正在准备磁盘"
        };
        return $"{letter}:  ·  {action}  ·  {percent}%";
    }

    internal static string ConfirmingDrive(char letter) => UiLanguage.English ?
        $"Confirming that Windows can open {letter}: …" :
        $"正在确认 Windows 能否打开 {letter}: …";

    internal static string CreatingDrive(object? value0) =>
        UiLanguage.English ?
            $"Creating {value0}: on this PC. Keep its files in place." :
            $"正在本机创建 {value0}:，请勿移动相关文件。";
    internal static string CreatingVersion(object? value0) =>
        UiLanguage.English ?
            $"Checking the original and creating {value0}: as a new version. Keep its files in place." :
            $"正在核对原件并创建新版本 {value0}:，请勿移动相关文件。";
    internal static string CheckingHistory(object? value0) =>
        UiLanguage.English ?
            $"Checking the source and history for drive {value0}: …" :
            $"正在核对 {value0}: 的原件和历史…";
    internal static string PrepareNative(object? value0) =>
        UiLanguage.English ?
            $"Preparing the base and writable volume for drive {value0}: …" :
            $"正在准备 {value0}: 的底本和可写新卷…";
    internal static string SourceChanged =>
        UiLanguage.English ?
            "The source volume changed. Check it again." :
            "来源卷信息已变化。请重新核对。";
    internal static string NativeCanceled =>
        UiLanguage.English ?
            "Canceled. Refresh the list and keep the original image and any workspace already created." :
            "已取消。请刷新盘符列表并保留来源镜像及已创建的工作区。";
    internal static string WritableChanged =>
        UiLanguage.English ?
            "The writable drive session changed." :
            "可写盘的会话已变化。";
    internal static string Created(object? value0) =>
        UiLanguage.English ?
            $"{value0}: created. Open it below and choose Disconnect and save when finished." :
            $"{value0}: 已创建。可从下方打开，完成后请点「卸载并保存」。";
    internal static string CreatedExplorer(object? value0) =>
        UiLanguage.English ?
            $"Asked Explorer to open {value0}: for editing. Close files and choose Disconnect and save when finished." :
            $"已请求打开 {value0}:。完成后请关闭文件，点「卸载并保存」。";
    internal static string ReadyForEdit(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}: ready. Edit regular files in Explorer. Close them and choose Disconnect and save to produce {value1}." :
            $"{value0}: 已挂载。可在资源管理器中编辑普通文件。关闭文件并选择「卸载并保存」后生成 {value1}。";
    internal static string RefreshCreated(object? value0) =>
        UiLanguage.English ?
            $"{value0}: created. Refresh the list to confirm it opened." :
            $"{value0}: 已创建，但未能确认打开。请刷新后核对磁盘。";
    internal static string PreviewCanceled =>
        UiLanguage.English ?
            "Preview canceled. No recovery copy was created." :
            "已取消预览，没有创建恢复副本。";
    internal static string Done => UiLanguage.English ? "Done" : "完成";
    public static string Cancel => UiLanguage.English ? "Cancel" : "取消";
    internal static string RecoveryVerified =>
        UiLanguage.English ?
            "Recovery copy created and verified" :
            "恢复副本已创建并核验";
    internal static string RecoveryPreview => UiLanguage.English ? "Preview recovery" : "预览恢复范围";
    internal static string RecoveryBoundary(object? value0,object? value1) =>
        UiLanguage.English ?
            $"The copy keeps changes through commit {value0:N0}. It excludes {value1:N0} uncommitted bytes at the end. " :
            $"只保留到第 {value0:N0} 次完整提交。副本不含末尾 {value1:N0} 字节未提交记录，";
    internal static string RecoveryWarning =>
        UiLanguage.English ?
            "Recent edits may be missing. Keep the original image and workspace. The copy still needs the original image and may contain older data." :
            "最近编辑可能缺失。请保留原镜像和原工作区。副本仍需原镜像，也可能包含旧内容。";
    internal static string RecoveryImage(object? value0) =>
        UiLanguage.English ?
            $"Source image    {value0}" :
            $"原镜像    {value0}";
    internal static string RecoveryWorkspace(object? value0) =>
        UiLanguage.English ?
            $"Original workspace    {value0}" :
            $"原工作区    {value0}";
    internal static string RecoveryCopy => UiLanguage.English ? "Recovery copy" : "恢复副本";
    internal static string ProposedCopy => UiLanguage.English ? "Proposed copy" : "拟新建副本";
    internal static string KeepCommit(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Keep through commit {value0:N0}    Exclude {value1:N0} uncommitted bytes" :
            $"保留第 {value0:N0} 次提交    舍去 {value1:N0} 字节未提交记录";
    internal static string CopySize(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"Original {value0:N0} bytes    Copy {value1:N0} bytes    Verified blocks {value2:N0}" :
            $"原工作区 {value0:N0} 字节    副本 {value1:N0} 字节    已核对 {value2:N0} 个数据块";
    internal static string SourceDigest(object? value0) =>
        UiLanguage.English ?
            $"Original workspace SHA-256    {value0}" :
            $"原工作区 SHA-256    {value0}";
    internal static string Copy => UiLanguage.English ? "Copy" : "副本";
    internal static string ExpectedCopy => UiLanguage.English ? "Expected copy" : "预计副本";
    internal static string RecoveryKeep =>
        UiLanguage.English ?
            "Keep both the image and original workspace. A valid journal can still be an older version." :
            "请同时保留原镜像和原工作区。副本可能含旧内容。仅凭日志不能排除整段回滚。";
    internal static string RecoveryComplete =>
        UiLanguage.English ?
            "Copy verified. The original workspace is selected. Check recent edits." :
            "副本已核验，仍选中原工作区。请核对最近编辑。";
    internal static string RecoveryCheckPaths =>
        UiLanguage.English ?
            "Nothing has been written. Check the full paths and recovery scope before you create a copy." :
            "尚未写入。请核对完整路径和恢复范围，再确认创建。";
    internal static string RecoveryNeedsSource =>
        UiLanguage.English ?
            "Choose a single source image or the demo, then open the existing workspace." :
            "请先选择单个原镜像或示例，再打开已有的工作区。";
    internal static string CheckingRecovery =>
        UiLanguage.English ?
            "Checking the original, last complete commit and destination…" :
            "正在核对原件、最后的完整提交和目标位置…";
    internal static string PreviewChanged =>
        UiLanguage.English ?
            "The selection changed. Run the preview again." :
            "选择已变化，请重新预览。";
    internal static string CreatingRecovery =>
        UiLanguage.English ?
            "Rechecking the original and creating a recovery copy…" :
            "正在重新核对原件并创建恢复副本…";
    internal static string RecoveryMismatch =>
        UiLanguage.English ?
            "The result differs from the preview. Keep the originals and verify the copy before using it." :
            "实际回执与预览不符。请保留原件，核对副本后再使用。";
    internal static string RecoveryCanceled =>
        UiLanguage.English ?
            "Recovery canceled. Keep the original workspace. Do not use .partial files." :
            "已取消恢复。请保留原工作区，不要使用 .partial 文件。";
    internal static string JournalReceipt(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"{value0:HH:mm:ss}  ·  Image workspace  ·  {value1}  ·  Commit {value2:N0}" :
            $"{value0:HH:mm:ss}  ·  镜像工作区  ·  {value1}  ·  第 {value2:N0} 次提交";
    internal static string JournalHashMissing =>
        UiLanguage.English ?
            "Could not verify the final workspace digest. Keep the original and workspace." :
            "这次卸载未能确认工作区摘要。请保留原件和工作区。";
    internal static string ExportHintDisconnected =>
        UiLanguage.English ?
            "Disconnect first to export a supported app-created volume and its local edits to a separate APFS image." :
            "先卸载，再将本程序创建的标准新卷和工作区另存为独立的 APFS 镜像。";
    internal static string CheckBeforeOpen =>
        UiLanguage.English ?
            "The app will check the entire workspace against your saved version before you can edit it." :
            "已保留版本记录。允许编辑前，程序会核对整个工作区，确认与记录一致。";
    internal static string ExportDigest =>
        UiLanguage.English ?
            "The last saved digest is available. The entire workspace will be checked before export." :
            "已保留上次卸载的摘要。会在另存前再次核对完整工作区。";
    internal static string ExportChoose =>
        UiLanguage.English ?
            "Select the original image created by this app and a disconnected workspace." :
            "请先选择本程序创建的原镜像和已卸载的工作区。";
    internal static string ExportBlocked =>
        UiLanguage.English ?
            "This drive is ineligible for export. Refresh the drive list." :
            "该盘符不符合另存条件。请先刷新盘符列表。";
    internal static string ExportIncomplete(object? value0) =>
        UiLanguage.English ?
            $"{value0}: disconnected. Export was incomplete. Retry Save APFS image with the selected source and workspace." :
            $"{value0}: 已卸载，未完成另存。原镜像和工作区已选中，可点「另存 APFS 镜像」重试。";
    internal static string ExportComplete(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}: disconnected. New image verified and saved to {value1}. " :
            $"{value0}: 已卸载，新镜像已核验并保存在 {value1}。";
    internal static string RefreshFailed => UiLanguage.English ? "Could not refresh the list." : "列表更新失败。";
    internal static string ExportEdit =>
        UiLanguage.English ?
            "New image verified. Choose New workspace and a local file to edit." :
            "新镜像已核验。请点「新建工作区」，选好本地改动文件后即可挂载编辑。";
    internal static string ExportReadOnly =>
        UiLanguage.English ?
            "New image verified. Mount it read-only or create a workspace to edit it." :
            "新镜像已核验。可以直接只读挂载，或新建工作区继续编辑。";
}

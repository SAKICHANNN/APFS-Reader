using Apfs.Reader;

namespace Apfs.Desktop;

public static partial class DriveText
{
    public static string SelectWorkspace => UiLanguage.English ? "Select a workspace" : "请选择改动文件";
    internal static string SelectExisting => UiLanguage.English ? "Open workspace" : "挂载工作区";
    public static string ReadOnlyMount => UiLanguage.English ? "Mount read-only" : "只读挂载";
    internal static string CreateNote =>
        UiLanguage.English ?
            "Create a new local workspace. Existing files will be preserved." :
            "新建本机工作区，已有文件不会被覆盖";
    internal static string DefaultWorkspace => UiLanguage.English ? "APFS edits.apfswork" : "APFS 本地改动.apfswork";
    internal static string WorkspaceQuestion =>
        UiLanguage.English ?
            "Choose the workspace for this image" :
            "选择与此镜像匹配的工作区";
    internal static string WorkspaceFilter => UiLanguage.English ? "Local workspace|*.apfswork" : "本地改动文件|*.apfswork";
    internal static string EditingUnsupported =>
        UiLanguage.English ?
            "Select a source that supports local editing." :
            "请先选择可编辑的来源。";
    internal static string ChooseLocal =>
        UiLanguage.English ?
            "Choose a local .apfswork file." :
            "请选择本机的 .apfswork 文件。";
    internal static string NewPrefix => UiLanguage.English ? "New  ·  " : "新建  ·  ";
    internal static string OpenPrefix => UiLanguage.English ? "Open  ·  " : "打开  ·  ";
    internal static string RecoverTo =>
        UiLanguage.English ?
            "Choose a new location for the recovered copy, then preview the recoverable changes" :
            "为恢复副本选择新位置，下一步预览恢复范围";
    internal static string CompactTo =>
        UiLanguage.English ?
            "Save the current changes to a new file" :
            "另存当前改动，不覆盖已有文件";
    internal static string RecoveryName => UiLanguage.English ? "Recovered copy.apfswork" : "恢复副本.apfswork";
    internal static string CurrentSuffix => UiLanguage.English ? " · Current.apfswork" : " · 当前版.apfswork";
    internal static string SelectExistingFirst =>
        UiLanguage.English ?
            "Choose an existing local workspace first." :
            "请先选择已有的本地工作区。";
    internal static string CheckingWorkspace =>
        UiLanguage.English ?
            "Checking the source image and workspace…" :
            "正在核对原镜像和工作区…";
    internal static string ReceiptMismatch =>
        UiLanguage.English ?
            "This workspace differs from the saved version. Keep both copies and check the original." :
            "工作区与核对记录不符，可能选中了旧版本。请保留两份文件并核对来源。";
    internal static string WorkspaceVerified(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Verified {value0} ({value1}). The original workspace is still selected." :
            $"已核验另存文件 {value0}，{value1}。选中的仍是原工作区。";
    internal static string NoSavedChanges =>
        UiLanguage.English ?
            "No changes have been saved to this workspace." :
            "工作区尚无改动。";
    internal static string CompactedSize(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Workspace size {value0}. Estimated compacted size {value1}." :
            $"工作区 {value0}。压实后预计 {value1}。";
    internal static string OlderCopy =>
        UiLanguage.English ?
            "This check alone cannot rule out an older copy." :
            "本次测量不能排除旧副本。";
    internal static string MatchesReceipt =>
        UiLanguage.English ?
            "Matches the saved workspace check." :
            "与工作区核对记录相符。";
    internal static string CommitChecked(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"Verified commit {value0:N0} and {value1:N0} data blocks. {value2}" :
            $"第 {value0:N0} 次提交，{value1:N0} 个数据块核对通过。{value2}";
    internal static string WorkspaceHash(object? value0) =>
        UiLanguage.English ?
            $"\nCurrent workspace SHA-256  {value0}" :
            $"\n当前工作区 SHA-256  {value0}";
    internal static string VerifyCanceled =>
        UiLanguage.English ?
            "Canceled. Keep the original workspace. Do not use an unverified copy." :
            "已取消。请保留原工作区。若已生成另存文件，请勿使用未核验的副本。";
    internal static string PreviousLetter(object? value0) =>
        UiLanguage.English ?
            $"The previous letter {value0}: is unavailable. Choose another free letter." :
            $"原选盘符 {value0}: 暂不可用。请重新选择空闲盘符。";
    internal static string ReviewRecovery =>
        UiLanguage.English ?
            "Confirm or cancel the recovery preview first." :
            "请先确认或取消恢复预览。";
    internal static string WinFspMissing =>
        UiLanguage.English ?
            "WinFsp x64 or its .NET interface is missing." :
            "缺少 WinFsp x64 或 .NET 组件。";
    internal static string LettersExhausted => UiLanguage.English ? "No free drive letters." : "当前没有空闲盘符。";
    internal static string SelectLetter => UiLanguage.English ? "Choose a free drive letter." : "请重新选择空闲盘符。";
    internal static string MountHint =>
        UiLanguage.English ?
            "Assign a Windows drive letter that stays available after you close this window." :
            "创建独立的 Windows 盘符。关闭此窗口不会卸载。";
    internal static string ActionCanceled =>
        UiLanguage.English ?
            "Canceled. Refresh to check your drives." :
            "已取消。可以刷新查看连接状态。";
    internal static string RefreshAfterCancel =>
        UiLanguage.English ?
            "Canceled. Press F5 to refresh drive status." :
            "操作已取消。可按 F5 刷新挂载状态。";
    internal static string CheckingDrives => UiLanguage.English ? "Checking open drives…" : "正在检查已打开的磁盘…";
    internal static string CheckingWorkers => UiLanguage.English ? "Checking background drives…" : "正在核实后台盘符…";
    internal static string WinFspInstall =>
        UiLanguage.English ?
            "Install WinFsp x64 with the .NET interface to use drive letters." :
            "缺少 WinFsp。请先安装包含 .NET 组件的 WinFsp x64。";
    internal static string SavingHint =>
        UiLanguage.English ?
            "Keep the drive connected. When saving finishes, press F5 before disconnecting." :
            "请保持盘符连接。保存完成后按 F5 刷新，再执行卸载。";
    internal static string RetryUnverified =>
        UiLanguage.English ?
            "Some drives could not be verified. Press F5 to retry. You can still manage verified drives." :
            "部分盘符未能核实。请稍后按 F5 刷新，已核实的盘符仍可管理。";
    internal static string VerifiedCopyNote =>
        UiLanguage.English ?
            "For important files, open Browse and verify and use verified copy." :
            "需要重新复制重要文件时，点「浏览与核对」，使用校验复制。";
    internal static string KeepOriginals =>
        UiLanguage.English ?
            "Keep the originals until you have verified your copies." :
            "请保留原件，核对副本后再清理。";
    internal static string FreeLetterNeeded =>
        UiLanguage.English ?
            "No free drive letters. Disconnect a drive you no longer need." :
            "没有空闲盘符。可以先卸载不再使用的盘符。";
    internal static string Ready => UiLanguage.English ? "Ready." : "准备就绪。";
    internal static string ActivityHint =>
        UiLanguage.English ?
            "Press F5 to update drive activity. Finish copying and close files before disconnecting." :
            "用 F5 更新盘符和读取统计。卸载前请结束复制并关闭文件。";
    internal static string SavingSuffix =>
        UiLanguage.English ?
            "   ·   Saving files. Keep connected." :
            " 正在保存文件。请勿断开。";
    internal static string CheckpointSavingSuffix =>
        UiLanguage.English ?
            "   ·   Saving and checking APFS checkpoints. Keep connected." :
            " 正在保存并复核 APFS 检查点。请勿断开。";
    internal static string UnknownStateSuffix =>
        UiLanguage.English ?
            " could not be verified and may still be in use." :
            " 暂时无法核实，可能仍在使用。";
    internal static string Updated(object? value0) =>
        UiLanguage.English ?
            $"Updated {value0:HH:mm:ss}" :
            $"更新于 {value0:HH:mm:ss}";
    internal static string FindingPartitions => UiLanguage.English ? "Looking for APFS partitions…" : "正在查找 APFS 分区…";
    internal static string FoundPartitions(object? value0) =>
        UiLanguage.English ?
            $"Available APFS partitions · {value0}. " :
            $"可选 APFS 分区 {value0} 个。";
    internal static string SkippedPartitions(object? value0) =>
        UiLanguage.English ?
            $"Other partitions that could not be opened safely · {value0}. Check the device overview. " :
            $"另有 {value0} 个分区无法安全地在后台挂载，请在设备概览中核查。";
    internal static string SelectPartition =>
        UiLanguage.English ?
            "Select a partition from the list." :
            "请先从列表中选定目标分区。";
    internal static string ImagePrefix => UiLanguage.English ? "Image  ·  " : "镜像  ·  ";
    internal static string MultipleVolumes =>
        UiLanguage.English ?
            "For an image with multiple partitions or volumes, select a volume in Browse and verify, then open Drives." :
            "多分区或多卷镜像请在文件浏览窗口打开。选好卷后，再点「盘符管理」。";
    internal static string SelectLocal => UiLanguage.English ? "Select a local workspace." : "请先选择本机工作区。";
    internal static string PreparingDrive(object? value0) =>
        UiLanguage.English ?
            $"Preparing {value0}: …" :
            $"正在准备 {value0}: …";
    internal static string Connected(object? value0) =>
        UiLanguage.English ?
            $"{value0}: is connected. You can close this window." :
            $"{value0}: 已挂载。关闭窗口后仍可用。";
    internal static string WorkspaceConnected(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}: is using a local workspace. Edits are saved only to {value1}." :
            $"{value0}: 已挂载本地工作区，编辑只保存在 {value1}。";
    internal static string SessionUnconfirmed =>
        UiLanguage.English ?
            "Could not confirm this session again." :
            "无法再次确认该会话。";
    internal static string ConnectedRefreshFailed(object? value0) =>
        UiLanguage.English ?
            $"{value0}: was connected, but the drive list could not be refreshed." :
            $"已收到 {value0}: 的挂载确认，列表更新失败。";
    internal static string CheckingOpenFiles(object? value0) =>
        UiLanguage.English ?
            $"Checking for open files on {value0}: …" :
            $"正在检查 {value0}: 的文件占用情况…";
    internal static string SavingImage(char letter,NativeSaveStep step) => (step,UiLanguage.English) switch
    {
        (NativeSaveStep.CheckingFiles,true) => $"Checking open files and saving changes on {letter}: …",
        (NativeSaveStep.CheckingFiles,false) => $"正在检查 {letter}: 的文件占用情况并保存改动…",
        (NativeSaveStep.VerifyingImage,true) => $"Verifying the {letter}: image. Keep the drive connected.",
        (NativeSaveStep.VerifyingImage,false) => $"正在核对 {letter}: 的镜像，请保持硬盘连接…",
        (NativeSaveStep.WaitingForDeviceEdits,true) =>
            $"Waiting for {letter}: to close and verify local changes. Keep the disk connected.",
        (NativeSaveStep.WaitingForDeviceEdits,false) =>
            $"正在等待 {letter}: 关闭并核对本地改动，请保持硬盘连接…",
        _ => CheckingOpenFiles(letter)
    };
    internal static string Disconnected(object? value0) =>
        UiLanguage.English ?
            $"{value0}: disconnected. " :
            $"{value0}: 已卸载。";
    internal static string EjectHint =>
        UiLanguage.English ?
            "Use Windows Safely Remove Hardware before unplugging." :
            "拔线前请从 Windows 安全移除设备。";
    internal static string SavedCheckpoint(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Saved {value0} at checkpoint {value1}. " :
            $"已生成 {value0}，检查点 {value1}。";
    internal static string NeverMountBoth =>
        UiLanguage.English ?
            "Do not mount the old and new images at the same time. " :
            "请勿同时挂载新旧镜像。";
    internal static string KeepBaseAndLog => UiLanguage.English ? "Keep the base image and workspace. " : "请保留底本和工作区。";
    internal static string SaveKey =>
        UiLanguage.English ?
            "Expand Saved receipts and save the continuation key." :
            "请展开「保存回执」并另存接续凭据。";
    internal static string ImageHash(object? value0) =>
        UiLanguage.English ?
            $"\nWhole .img file SHA-256  {value0}" :
            $"\n整份 .img 文件 SHA-256  {value0}";
    internal static string DeviceWorkspaceVerified(object? value0) =>
        UiLanguage.English ?
            $"Workspace verified. Expand Saved receipts and save the device receipt, or keep separate index and workspace digests.\nSHA-256  {value0}" :
            $"已核对工作区。请展开「保存回执」并保存设备凭证，或单独保留索引和工作区摘要。\nSHA-256  {value0}";
    internal static string RecordedHash =>
        UiLanguage.English ?
            "The current workspace digest was recorded." :
            "已记录本次工作区摘要。";
    internal static string SeparateHash =>
        UiLanguage.English ?
            "Keep the workspace digest separately." :
            "请单独保存工作区摘要。";
    internal static string JournalDigest(object? value0) =>
        UiLanguage.English ?
            $"\nWorkspace SHA-256  {value0}" :
            $"\n工作区 SHA-256  {value0}";
    internal static string ImageSaved(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}: saved as {value1} and disconnected. Keep the original and the change file. " :
            $"{value0}: 已保存为 {value1} 并卸载。请保留原件和改动文件。";
    internal static string OpenOneVersion =>
        UiLanguage.English ?
            "Do not open both versions at once. " :
            "请勿同时打开新旧版本。";
    internal static string SaveBeforeEditing =>
        UiLanguage.English ?
            "Use Save edit receipt before your next edit." :
            "下次要继续编辑，请先点「保存编辑凭证」。";
    internal static string OpenImageNote =>
        UiLanguage.English ?
            "Use Open image to view the disk image." :
            "可以用「打开镜像」查看磁盘文件。";
    internal static string DeviceEditsSaved(object? value0) =>
        UiLanguage.English ?
            $"{value0}: disconnected. Edits stay on this PC. Choose Save device receipt. Use Windows Safely Remove Hardware before unplugging." :
            $"{value0}: 已卸载。改动留在本机，请点「保存设备凭证」。拔线前请从 Windows 安全移除硬盘。";
    internal static string LocalEditsSaved(object? value0) =>
        UiLanguage.English ?
            $"{value0}: disconnected. Edits stay on this PC and the original is unchanged. Keep the entry in Saved receipts." :
            $"{value0}: 已卸载。改动留在本机，原件保持不变。请保留「保存回执」中的本次记录。";
    internal static string RefreshOthersFailed =>
        UiLanguage.English ?
            "Could not refresh the other drives." :
            "其他盘符刷新失败。";
    public static string CopyDigest => UiLanguage.English ? "Copy digest" : "复制摘要";
    internal static string Stopping => UiLanguage.English ? "Stopping…" : "正在停止本次操作…";
}

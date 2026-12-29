namespace Apfs.Desktop;

public static partial class DriveText
{
    internal static string LocalDrive => UiLanguage.English ? "Local drive" : "本机盘";
    internal static string LocalDiskEdits => UiLanguage.English ? "Local edits to disk" : "硬盘的本机改动";
    internal static string Disk => UiLanguage.English ? "Disk" : "硬盘";
    internal static string PendingCount(object? value0) =>
        UiLanguage.English ?
            $"Unsaved edit receipts · {value0}" :
            $"还有 {value0} 份编辑凭证未保存";
    internal static string WorkspaceRecord(long step)=>UiLanguage.English ?
        $"Workspace check  ·  Step {step:N0}" : $"工作区核对记录  ·  第 {step:N0} 步";
    internal static string UnsavedRecords(int count)=>UiLanguage.English ?
        $"Save your records before closing  ·  {count}" : $"还有 {count} 份记录未保存";
    internal static string KeepWorkspaceChecks=>UiLanguage.English ?
        "Save these records in a trusted local folder, separate from your files. To resume a drive, use the check from its last disconnect. This list disappears when you close the window." :
        "请选择可信的本机文件夹，和原件分开保存。继续编辑时请用该盘上次断开时的核对记录。关闭窗口后，这份列表就会消失。";
    internal static string SaveInstructions =>
        UiLanguage.English ?
            "Your edits are on this PC. Keep these receipts for next time. Choose a trusted local folder separate from the originals. " :
            "改动已保存在电脑上。下次继续编辑还需要下列凭证。请选一个可信的本机文件夹，与原件分开保管。";
    internal static string LostReceipts =>
        UiLanguage.English ?
            "You cannot retrieve these receipts here after closing." :
            "关窗后不能再从这里取回凭证。";
    public static string SaveAndClose => UiLanguage.English ? "Save and close…" : "保存并关闭…";
    internal static string SaveClose => UiLanguage.English ? "Save all and close…" : "全部保存并关闭…";
    internal static string StoppingReceipts =>
        UiLanguage.English ?
            "Stopping. Saved receipts will be kept." :
            "正在停止。已保存的凭证会保留。";
    internal static string PendingChanged =>
        UiLanguage.English ?
            "The pending receipts changed. Review the list again." :
            "待保存的记录已变化，请重新确认。";
    internal static string SaveDirectory =>
        UiLanguage.English ?
            "Save records in a local folder separate from the originals" :
            "将列出的记录另存到本机文件夹，与原件分开保管";
    internal static string VerifyDestination =>
        UiLanguage.English ?
            "The pending receipts changed. Choose the destination again." :
            "待保存的记录已变化，请重新选择位置。";
    internal static string StopSaving => UiLanguage.English ? "Stop saving" : "停止保存";
    internal static string SavingReceipts => UiLanguage.English ? "Saving and verifying records…" : "正在保存和核对记录…";
    internal static string Stopped => UiLanguage.English ? "Stopped. " : "已停止。";
    public static string Back => UiLanguage.English ? "Back" : "返回";
    internal static string SavedCount(object? value0) =>
        UiLanguage.English ?
            $"Saved receipts · {value0}. " :
            $"已保存 {value0} 份。";
    internal static string ReceiptsChanged => UiLanguage.English ? "The pending receipts changed. " : "待保存的记录已变化。";
    internal static string UnsavedOnly =>
        UiLanguage.English ?
            "Only unsaved records are listed above." :
            "上方仅列出还没保存的记录。";
    internal static string AllSaved =>
        UiLanguage.English ?
            "All receipts are saved. The window remains open." :
            "所有凭证都已保存，窗口已保留。";
    internal static string ManagerBusy =>
        UiLanguage.English ?
            "Finish the current action or workspace selection in Drives, then select the volume again." :
            "盘符管理中还有操作或工作区选择。请处理后再从浏览窗口选择卷。";
    internal static string ReceiptIncomplete =>
        UiLanguage.English ?
            "The device receipt is incomplete. Check the source." :
            "收到的设备回执不完整，请核对来源。";
    internal static string WorkspaceDigestMissing =>
        UiLanguage.English ?
            "The device workspace closed without a final digest. Keep the original." :
            "设备工作区已关闭，但没有可用的最终摘要。请保留原件。";
    internal static string EmptyWorkspace => UiLanguage.English ? "Empty workspace disconnected" : "空工作区卸载";
    internal static string ClosedCommits(object? value0) =>
        UiLanguage.English ?
            $"Disconnected · Commits {value0:N0}" :
            $"卸载 · {value0:N0} 次提交";
    public static string CopyKey => UiLanguage.English ? "Copy continuation key" : "复制接续凭据";
    public static string ContinuationHint =>
        UiLanguage.English ?
            "Keep this key to continue from this version." :
            "接续此版本时，还需这份凭据。";
    public static string ContinuationKey => UiLanguage.English ? "Continuation key from this session" : "本次卸载的接续凭据";
    internal static string DeviceHash(object? value0) =>
        UiLanguage.English ?
            $"Volume  {value0:D}    ·    SHA-256" :
            $"卷  {value0:D}    ·    SHA-256";
    internal static string ReceiptNote =>
        UiLanguage.English ?
            "A device receipt can supply both digests next time." :
            "继续编辑时，一条设备回执可代替两项摘要。";
    internal static string CopyDeviceReceipt => UiLanguage.English ? "Copy device receipt" : "复制设备回执";
    internal static string SessionReceipt => UiLanguage.English ? "Device receipt from this session" : "本次卸载的设备回执";
    internal static string JournalHash(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Workspace SHA-256    ·    Base {value0}    ·    Volume {value1:D}" :
            $"工作区 SHA-256    ·    底本 {value0}    ·    卷 {value1:D}";
    internal static string DiskHash =>
        UiLanguage.English ?
            "Full disk image (.img)  ·  SHA-256" :
            "完整磁盘镜像文件（.img）  ·  SHA-256";
    internal static string VolumeHash(object? value0) =>
        UiLanguage.English ?
            $"Image volume  {value0:D}    ·    SHA-256" :
            $"镜像卷  {value0:D}    ·    SHA-256";
    internal static string Copied => UiLanguage.English ? "Copied" : "已复制";
    internal static string CopyAgain => UiLanguage.English ? "Copy again" : "重试复制";
    internal static string DeviceChanged =>
        UiLanguage.English ?
            "The selected device or drive letter changed. Check it again." :
            "所选设备或盘符已变化，请重新核对。";
    internal static string LocalSelectionChanged =>
        UiLanguage.English ?
            "The selection changed. Check the disk and local files again." :
            "选择已变化，请重新核对硬盘和本机文件。";
    internal static string PrepareDevice =>
        UiLanguage.English ?
            "Preparing a workspace. The source stays read-only…" :
            "正在准备设备工作区，原盘保持只读…";
    internal static string CheckDevice =>
        UiLanguage.English ?
            "Checking the disk and local files. The source stays read-only…" :
            "正在核对硬盘和本机文件，原盘保持只读…";
    // Only known phase notices belong here. Worker diagnostics, names and
    // paths cannot impersonate a status or a successful connection.
    internal static string DeviceStep(string message,char letter)=>message switch
    {
        "请在 Windows 提示时确认只读访问设备。" => BridgeHint,
        "正在核对分区索引和当前设备。源盘保持只读，改动只存到本地工作区…" => CheckDevice,
        "正在核对 APFS 检查点和卷身份…" => UiLanguage.English ?
            "Checking the selected volume and its version…" : "正在核对所选卷和版本…",
        "正在读取目录和文件位置…" => LoadingDirectory,
        "正在核对空间分配记录…" => UiLanguage.English ?
            "Checking how the disk stores your files…" : "正在核对文件占用的磁盘空间…",
        "正在核对当前卷及独立目标盘，新建本地工作区…" => PrepareDevice,
        "正在核对当前卷、独立目标盘及上次的工作区摘要…" => UiLanguage.English ?
            "Checking the disk and your last saved changes…" : "正在核对硬盘和上次保存的改动…",
        _ when message==$"正在将本地工作区接入 Windows {letter}: …" => UiLanguage.English ?
            $"Connecting {letter}: to Windows. Edits stay on this PC." : $"正在接入 {letter}:，改动仅保存在本机。",
        _ => CheckDevice
    };

    internal static string DeviceMismatch =>
        UiLanguage.English ?
            "The new drive does not match the verified device workspace." :
            "新盘符与已核对的设备工作区不符。";
    internal static string DeviceConnected(object? value0) =>
        UiLanguage.English ?
            $"{value0}: is connected. Open or disconnect it safely below." :
            $"{value0}: 已连接，未打开资源管理器。请从下方打开或安全卸载。";
    internal static string DeviceExplorer(object? value0) =>
        UiLanguage.English ?
            $"Asked Explorer to open {value0}: for local editing. Save the device receipt after disconnecting." :
            $"已请求打开 {value0}:。改动只保存在电脑上。请在卸载后保存设备凭证。";
    internal static string DeviceWorkspaceOpen(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}: is using a device workspace. Changes are saved only to {value1}. " :
            $"{value0}: 已挂载设备工作区。改动只保存在 {value1}。";
    internal static string EditsOnComputer(string name) => UiLanguage.English ?
        $"Edits saved on this PC  ·  {name}" : $"改动已保存在电脑上  ·  {name}";
    internal static string DeviceReceiptNeeded => UiLanguage.English ?
        "Save the device receipt before closing. Keep the original disk, index and local changes to continue editing." :
        "关闭窗口前请另存设备凭证。下次编辑还需要原盘、索引和改动文件。";
    internal static string DeviceReceiptSaved => UiLanguage.English ?
        "Device receipt saved and checked. Keep it with the original disk, index and local changes." :
        "设备凭证已另存并核对。请同时保留原盘、索引和改动文件。";
    internal static string SavingDeviceReceipt => UiLanguage.English ?
        "Saving and checking the device receipt…" : "正在保存并核对设备凭证…";
    internal static string DeviceReceiptFilter => UiLanguage.English ?
        "APFS device receipt|*.apfsdevice" : "APFS 设备凭证|*.apfsdevice";
    internal static string DeviceReceiptLocation => UiLanguage.English ?
        "Save the device receipt in a trusted location on this PC" : "请将设备凭证另存到可信的本机位置";
    internal static string KeepDeviceReceipt =>
        UiLanguage.English ?
            "Save the device receipt after disconnecting." :
            "请在卸载后另存设备凭证。";
    internal static string DeviceRefresh(object? value0) =>
        UiLanguage.English ?
            $"{value0}: is connected. Keep the disk plugged in and refresh to confirm it opened." :
            $"已收到 {value0}: 连接确认，未能确认打开。请刷新后核对并保持硬盘连接。";
}

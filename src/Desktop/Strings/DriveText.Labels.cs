namespace Apfs.Desktop;

public static partial class DriveText
{
    public static string AdvancedHeading => UiLanguage.English ? "Windows drives" : "Windows 盘符管理";
    public static string BackgroundHint =>
        UiLanguage.English ?
            "Drives stay connected when you close this window. Disconnect and eject before unplugging." :
            "关窗后盘符仍可用。拔线前先卸载并安全移除设备。";
    public static string NewWritable => UiLanguage.English ? "New drive" : "新建可写盘";
    public static string NewWritableHint =>
        UiLanguage.English ?
            "Create a local APFS test volume. Edit in Windows and disconnect to finish the image." :
            "创建一个小型 APFS 测试卷，在 Windows 中编辑并安全卸载后生成镜像";
    public static string ContinueHint =>
        UiLanguage.English ?
            "Verify a saved APFS image and edit a new version." :
            "核对已保存的 APFS 镜像，在新版本里继续编辑";
    public static string Refresh => UiLanguage.English ? "Refresh" : "刷新";
    public static string RefreshHint =>
        UiLanguage.English ?
            "Check background drives and read activity again  F5" :
            "重新核实后台挂载和读取活动  F5";
    public static string FindDisksHint =>
        UiLanguage.English ?
            "Find attached Mac disks and choose one to open" :
            "查找已连接的 Mac 硬盘，由你选择要打开的硬盘";
    public static string OpenImage => UiLanguage.English ? "Open image" : "打开镜像";
    public static string OpenImageHint =>
        UiLanguage.English ?
            "Open a disk image read-only or drop a local drive’s .apfswork file here to choose how to open it." :
            "只读打开磁盘镜像，或把本地盘的 .apfswork 文件拖到这里选择打开方式。";
    public static string PreviewSample => UiLanguage.English ? "Preview demo" : "预览示例";
    public static string PreviewHint => UiLanguage.English ?
        "Browse the built-in sample without a drive letter or device scan" : "在应用内查看示例，不分配盘符，也不扫描硬盘";
    internal static string PreviewBusy => UiLanguage.English ?
        "The browser is in use. Finish your work there and close it before previewing the demo." :
        "浏览窗口正在使用中。请先在该窗口完成操作并关闭它，再预览示例。";
    public static string TryDemo => UiLanguage.English ? "Mount demo" : "挂载示例盘";
    public static string DemoHint =>
        UiLanguage.English ?
            "Assign a free drive letter and open the read-only sample in Explorer" :
            "分配可用盘符，在资源管理器中打开只读示例盘";
    public static string EditLocally => UiLanguage.English ? "Edit locally" : "在本机编辑";
    public static string EditLocallyHint =>
        UiLanguage.English ?
            "Changes stay on this PC. The source is read-only. The first setup reads the entire partition twice." :
            "原盘只读，改动只保存在电脑上。首次编辑要完整读取两遍。";
    public static string Detect => UiLanguage.English ? "Find disks" : "检测磁盘";
    public static string DetectHint =>
        UiLanguage.English ?
            "Find APFS partitions without opening a drive" :
            "查找本机 APFS 分区，不会自动挂载";
    public static string NewImage => UiLanguage.English ? "New image" : "新建镜像";
    public static string NewImageHint =>
        UiLanguage.English ?
            "Create a blank APFS image on this PC" :
            "在本机新建空白 APFS 镜像文件";
    public static string PickImage => UiLanguage.English ? "Choose image" : "选择镜像";
    public static string PickImageHint => UiLanguage.English ? "Select a local APFS image" : "指定本地 APFS 镜像";
    public static string ConnectTitle => UiLanguage.English ? "Connect a drive" : "新建后台挂载";
    public static string SourceName => UiLanguage.English ? "Choose a source or volume" : "选择卷或来源";
    public static string LetterName => UiLanguage.English ? "Drive letter" : "后台盘符";
    public static string DeviceWorkspace => UiLanguage.English ? "Disk workspace…" : "设备工作区…";
    public static string DeviceWorkspaceHint =>
        UiLanguage.English ?
            "Keep the partition index and edits on this PC. The source stays read-only. Check interrupted workspaces here." :
            "在本机保存分区索引和改动，原 APFS 分区始终只读。也可核对断线后留下的工作区。";
    public static string LocalEdits => UiLanguage.English ? "Edit locally" : "本地可编辑";
    public static string LocalEditsHint =>
        UiLanguage.English ?
            "Keep edits on this PC and the original read-only. Requires the current view of a flat image or the demo." :
            "在本机另存改动，原镜像保持只读。仅支持当前版本的平面镜像和示例。";
    public static string ResourceForks => UiLanguage.English ? "Show Mac resource forks" : "提供 Mac 资源分支";
    public static string ResourceForksHint =>
        UiLanguage.English ?
            "Read supported forks via AFP_Resource streams. Ordinary copies can omit these streams." :
            "通过 AFP_Resource 命名流访问支持的分支。普通复制可能丢失分支。";
    public static string CheckSpace => UiLanguage.English ? "Check allocation first" : "挂载前核对空间分配";
    public static string CheckSpaceHint =>
        UiLanguage.English ?
            "Check metadata and allocation bitmaps. File contents still need separate verification." :
            "检查元数据和位图。无法由此断定所有文件的内容完整。";
    public static string KeepBase =>
        UiLanguage.English ?
            "Edits stay on this PC. Keep both the source image and the .apfswork file to reopen them." :
            "改动只保存在本机。重开时需要原镜像和 .apfswork 文件，请同时保留。";
    public static string FullRead =>
        UiLanguage.English ?
            "For the demo or a single raw image. Opening reads the entire image. Save changes on a fixed local NTFS drive." :
            "支持单个原始镜像或示例。挂载时读取完整镜像。改动文件须放在本机固定 NTFS 磁盘。";
    public static string NewWorkspace => UiLanguage.English ? "New workspace" : "新建工作区";
    public static string OpenWorkspace => UiLanguage.English ? "Open workspace" : "打开已有工作区";
    public static string VerifyEdits => UiLanguage.English ? "Verify edits" : "校验改动";
    public static string VerifyEditsHint =>
        UiLanguage.English ?
            "Recheck the source image, current commit and all referenced data blocks" :
            "重新核对原镜像、当前提交和所有有效数据块";
    public static string Compact => UiLanguage.English ? "Compact copy" : "压实另存";
    public static string CompactHint =>
        UiLanguage.English ?
            "Save the current state to a new .apfswork file and verify it. The original is preserved." :
            "当前版本另存为新的 .apfswork 并复核，保留原文件";
    public static string Recover => UiLanguage.English ? "Recover a copy…" : "恢复副本…";
    public static string RecoverHint =>
        UiLanguage.English ?
            "Preview the recoverable commits after an interruption, then confirm creation of a new file" :
            "工作区意外中断时，先预览可保留的提交，再确认生成新文件";
    public static string SaveImage => UiLanguage.English ? "Save APFS image" : "另存 APFS 镜像";
    public static string RecoverLimits =>
        UiLanguage.English ?
            "Disconnect first. Compacted and recovered copies still need the original image. Recovery requires an uncommitted tail." :
            "请先卸载。压实和恢复的副本仍需原镜像。恢复仅适用于尾部有未提交记录的工作区。";
    public static string RecoverScope =>
        UiLanguage.English ?
            "Recovery scope, full paths and SHA-256. Select all to copy" :
            "恢复范围、完整路径与 SHA-256，可全选复制";
    public static string RecoveryCheckName =>
        UiLanguage.English ?
            "I understand that uncommitted edits are excluded. I will keep the originals." :
            "我接受副本不含未提交的尾部，已确认保留原件";
    public static string RecoveryCheck =>
        UiLanguage.English ?
            "I will keep the originals. The copy excludes uncommitted edits." :
            "我接受副本不含未提交的尾部，会保留原件。";
    public static string CreateRecovered => UiLanguage.English ? "Create recovery copy" : "创建恢复副本";
    public static string CopyKeys =>
        UiLanguage.English ?
            "Select the box above and press Ctrl+A, then Ctrl+C to copy." :
            "可在上框按 Ctrl+A、Ctrl+C 复制。";
    public static string RiskCheck =>
        UiLanguage.English ?
            "I have reviewed the warnings and want to mount this version read-only." :
            "我已查看以上提示，仍要只读挂载这个版本";
    public static string AllReceipts => UiLanguage.English ? "Saved receipts from this window" : "本窗口的保存回执";
    public static string SaveDeviceReceipt => UiLanguage.English ? "Save device receipt" : "保存设备凭证";
    public static string SaveDeviceReceiptHint =>
        UiLanguage.English ?
            "Save a separate device receipt to use when reopening this workspace" :
            "保存为独立的设备凭证文件，下次打开这个工作区时可直接选择";
    public static string SaveReceipt => UiLanguage.English ? "Save receipt" : "另存回执";
    public static string SaveReceiptHint =>
        UiLanguage.English ?
            "Save this version’s volume ID, digest and continuation key to a trusted location" :
            "将本次成品的卷标识、摘要和接续凭据另存到可信位置";
    public static string ReceiptList => UiLanguage.English ? "Receipts created in this window" : "本窗口生成的保存回执";
    public static string SelectedDigest => UiLanguage.English ? "SHA-256 for the selected receipt" : "所选回执的 SHA-256";
    public static string KeepReceipts =>
        UiLanguage.English ?
            "This list clears when you close the window. Keep the digests and keys separate from the files you need to verify." :
            "关闭窗口后列表会清除。请将对应版本的摘要和凭据保存在可信位置，和待核对的文件分开。";
    public static string NewLocal => UiLanguage.English ? "New drive" : "新建本机盘";
    public static string NewLocalHint =>
        UiLanguage.English ?
            "Open a local drive for editing or create a fixed-size APFS image. Keep independent originals." :
            "新建本地编辑盘或固定容量的 APFS 镜像。实验功能，请另留原件。";
    public static string ResumeLocal => UiLanguage.English ? "Resume drive" : "继续编辑本机盘";
    public static string ResumeLocalHint =>
        UiLanguage.English ?
            "Reopen the workspace with its saved check, or continue from an APFS image." :
            "使用上次的核对记录继续编辑本地盘，或基于已有的 APFS 镜像创建新版本。";
    public static string VerificationWarning => UiLanguage.English ? "Drive verification notice" : "盘符核实提醒";
    public static string ConfirmedList => UiLanguage.English ? "Verified background drives" : "已核实的后台盘符";
    public static string Explorer => UiLanguage.English ? "Explorer" : "资源管理器";
    public static string ExplorerHint =>
        UiLanguage.English ?
            "Verify the connection and open this drive" :
            "核实挂载身份并打开此盘符";
    public static string DisconnectHint =>
        UiLanguage.English ?
            "Close open files before disconnecting" :
            "有文件在使用时会暂停卸载";
    public static string Export => UiLanguage.English ? "Disconnect and export…" : "卸载并另存…";
    public static string ExportHint =>
        UiLanguage.English ?
            "Choose a new file. Disconnect, verify and export a supported APFS volume created by this app." :
            "选择一个新文件，卸载后核对并另存本程序创建的标准 APFS 卷";
    public static string VolumeInformation =>
        UiLanguage.English ?
            "Volume ID, version and activity counts" :
            "卷标识、版本和访问计数";
    public static string ChooseSource => UiLanguage.English ? "Choose what to open" : "选择要打开的内容";
    public static string ChooseTitle => UiLanguage.English ? "What would you like to open?" : "要打开哪一个？";
    public static string SourceChoices => UiLanguage.English ? "Available volumes and drives" : "可选的卷或盘符";
    public static string Browse => UiLanguage.English ? "Browse and verify" : "浏览与核对";
    public static string BrowseHint =>
        UiLanguage.English ?
            "Browse files, inspect devices and verify copies. Disks are scanned only on request." :
            "打开设备概览、文件浏览和副本核对。仅在选择检测时查找磁盘。";
    public static string CopyDigestHint =>
        UiLanguage.English ?
            "Copy the full SHA-256 from this session to verify your image next time" :
            "复制本次卸载的完整 SHA-256，供下次继续编辑时核对";
    public static string Elapsed => UiLanguage.English ? "Elapsed time for this operation" : "本次操作已用时间";
    public static string Checking => UiLanguage.English ? "Checking background drives…" : "正在核实后台挂载…";
    public static string SaveBeforeClosing => UiLanguage.English ? "Save receipts before closing" : "关闭前保存凭证";
    public static string PendingReceipts => UiLanguage.English ? "Unsaved records" : "待保存的记录";
    public static string CloseWithoutSaving => UiLanguage.English ? "Close without saving" : "不保存凭证，关闭";
    internal static string SkipRecords => UiLanguage.English ? "Close without saving" : "不保存记录，关闭";
    public static string CloseHint =>
        UiLanguage.English ?
            "Closing keeps other drives connected. Disconnect and safely remove the disk in Windows before unplugging." :
            "关闭窗口不会卸载其他盘符。拔线前仍需卸载并在 Windows 中安全移除硬盘。";
}

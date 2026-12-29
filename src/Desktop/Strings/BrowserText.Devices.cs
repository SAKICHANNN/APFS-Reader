namespace Apfs.Desktop;

public static partial class BrowserText
{
    internal static string FilterType => UiLanguage.English ? "Filter the selection by type" : "按类型筛选所选范围";
    internal static string MissingRuntime => UiLanguage.English ? "WinFsp not found" : "未检测到 WinFsp";
    internal static string MissingDemo =>
        UiLanguage.English ?
            "Demo.apfs is missing from the application folder." :
            "未找到随附的 Demo.apfs。";
    internal static string NeedSource =>
        UiLanguage.English ?
            "Provide an image or offline index. For a split DMG, include all segments at once." :
            "请输入镜像或离线目录路径。分段 DMG 请一次传入全部文件。";
    internal static string Scanning => UiLanguage.English ? "Looking for APFS partitions…" : "正在检测本机 APFS 分区…";
    internal static string UnavailableCount(object? value0) =>
        UiLanguage.English ?
            $"Unavailable ({value0})" :
            $"未开放 {value0} 项";
    internal static string NotScanned => UiLanguage.English ? "No scan yet" : "尚未检测设备";
    internal static string ListUnavailable => UiLanguage.English ? "Device list unavailable" : "设备清单不可用";
    internal static string NoneAvailable => UiLanguage.English ? "No available APFS partitions" : "没有可选的 APFS 分区";
    internal static string NoneFound => UiLanguage.English ? "No APFS partitions found" : "没有检测到 APFS 分区";
    internal static string Partition(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Disk {value0} · Partition {value1}" :
            $"磁盘 {value0} · 分区 {value1}";
    internal static string PartitionInfo(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"{value0} · Capacity {value1} · Partition ID {value2}" :
            $"{value0} · 分区容量 {value1} · 分区标识 {value2}";
    internal static string LetterAtScan(object? value0) =>
        UiLanguage.English ?
            $" · Windows drive at scan time {value0}:" :
            $" · 检测时 Windows 盘符 {value0}:";
    internal static string PartitionHint =>
        UiLanguage.English ?
            "Use the arrow keys to move, Enter to select and the right arrow to see device details." :
            "上下键移动，回车选择分区。选中后按向右键移至设备详情按钮。";
    internal static string ScanFirst =>
        UiLanguage.English ?
            "Choose a local image below or scan for a connected disk." :
            "尚未检测设备。需要连接原盘时，请点击「重新检测」。";
    internal static string ListFailed =>
        UiLanguage.English ?
            "Windows could not list the devices. You can still open an image." :
            "无法读取 Windows 设备清单。镜像功能仍可使用。";
    internal static string PartitionCount(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Available partitions {value0} · Unavailable {value1}" :
            $"可选 {value0} 个分区，另有 {value1} 个暂未开放。";
    internal static string ConnectPrompt =>
        UiLanguage.English ?
            "Connect an external disk or open an image." :
            "连接外置磁盘，或从本机打开镜像。";
    internal static string Discovered(object? value0) =>
        UiLanguage.English ?
            value0 is 1?"Found one APFS partition. Browse it read-only.":$"Found {value0} APFS partitions. Select a source to browse it read-only." :
            $"已检测到 {value0} 个 APFS 分区。选择来源后，以只读方式浏览文件。";
    internal static string DropHint =>
        UiLanguage.English ?
            "Drop an image, sparse bundle or offline index here. Opening or mounting it leaves the source unchanged." :
            "可将镜像、稀疏包或离线目录拖入窗口。打开和挂载都不会更改源盘。";
    internal static string Selected => UiLanguage.English ? "Selected" : "已选中";
    internal static string Unselected => UiLanguage.English ? "Not selected" : "未选中";
    internal static string DuplicateId => UiLanguage.English ? "Duplicate GPT ID" : "GPT 标识重复";
    internal static string WaitingSelect => UiLanguage.English ? "Select a partition" : "等待选择";
    internal static string WaitingConnect => UiLanguage.English ? "Waiting for a disk" : "等待连接";
    internal static string WindowsLetter(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}  ·  Windows drive {value1}:" :
            $"{value0}  ·  Windows 盘符 {value1}:";
    internal static string Detected(object? value0) =>
        UiLanguage.English ?
            $"{value0}  ·  Detected" :
            $"{value0}  ·  已检测到";
    internal static string ChoosePartition => UiLanguage.English ? "Select a partition to read" : "请选择要读取的分区";
    internal static string NoDisk => UiLanguage.English ? "No APFS disk found" : "暂未检测到 APFS 磁盘";
    internal static string Unavailable =>
        UiLanguage.English ?
            "The detected APFS partitions cannot be opened" :
            "检测到的 APFS 分区暂不可打开";
    internal static string NoSelection => UiLanguage.English ? "Unavailable" : "无法选择";
    internal static string ScanIncomplete => UiLanguage.English ? "Scan incomplete" : "检测未完成";
    internal static string NotLoaded => UiLanguage.English ? "No devices scanned" : "设备清单尚未加载";
    internal static string Offline => UiLanguage.English ? "Offline" : "离线启动";
    internal static string ScanAgain => UiLanguage.English ? "Please scan again" : "请重新检测磁盘";
    internal static string ScanPending => UiLanguage.English ? "Scan needed" : "待重新检测";
    internal static string ScanHint =>
        UiLanguage.English ?
            "To see APFS devices, select Scan again." :
            "需要查看 APFS 设备时，请点击「重新检测」。";
    internal static string VerifyChoice =>
        UiLanguage.English ?
            "Select a partition on the left. Check its size and the first eight characters of its ID." :
            "从左侧选择分区，核对分区容量和标识前八位。";
    internal static string UnavailableHint =>
        UiLanguage.English ?
            "Select Unavailable above to see the reason for each partition." :
            "点击上方「未开放」查看各分区的原因。";
    internal static string RetryScan =>
        UiLanguage.English ?
            "Try scanning again in a moment. See details below." :
            "请稍后重新检测。详细信息见本页下方。";
    internal static string ConnectThenScan =>
        UiLanguage.English ?
            "Connect your disk and select Scan again." :
            "接入磁盘后，点击「重新检测」。";
    internal static string Gpt(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Disk {value0}   ·   Partition {value1}   ·   GPT" :
            $"磁盘 {value0}   ·   分区 {value1}   ·   GPT";
    internal static string CapacityAndId(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Capacity {value0}   ·   ID {value1}" :
            $"分区容量 {value0}   ·   标识 {value1}";
    internal static string IdConflict =>
        UiLanguage.English ?
            "Duplicate ID. Connect only the target disk, then scan again." :
            "标识重复。请只接入目标盘后重新检测。";
    internal static string SelectHint =>
        UiLanguage.English ?
            "↑ ↓ to move, Enter to select. Selection alone leaves the disk closed." :
            "↑ ↓ 移动，回车选择。选择不会打开磁盘。";
    internal static string TrySample =>
        UiLanguage.English ?
            "You can also open the built-in sample below." :
            "也可以先打开下方的内置示例卷。";
    internal static string OtherWriters =>
        UiLanguage.English ?
            "Admin approval required. Other apps may still write through the original drive letter." :
            "需管理员确认。仅本程序只读，原盘符仍可能写入。";
    internal static string NoLock =>
        UiLanguage.English ?
            "Admin approval required. Other apps may still write." :
            "需管理员确认。本程序只读访问，不锁定源盘。";
    internal static string BackVolume => UiLanguage.English ? "Back to volume" : "返回当前卷";
    public static string OpenReadOnly => UiLanguage.English ? "Open read-only" : "只读打开";
    public static string DeviceInfo => UiLanguage.English ? "Device details" : "设备详情";
    internal static string DeviceInfoHint =>
        UiLanguage.English ?
            "You can view details without administrator rights. When you choose Open read-only, Windows will ask permission to run the read-only helper." :
            "查看详情无需提权。点击「只读打开」时，Windows 用户账户控制 (UAC) 会请求以管理员权限运行只读助手。";
    internal static string Device => UiLanguage.English ? "Device" : "设备";
    internal static string Bus => UiLanguage.English ? "Bus" : "总线";
    internal static string DiskSize => UiLanguage.English ? "Disk size" : "磁盘容量";
    internal static string BytesAndSize(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}  ·  {value1:N0} bytes" :
            $"{value0}  ·  {value1:N0} 字节";
    internal static string PartitionSize => UiLanguage.English ? "Partition size" : "分区容量";
    internal static string ByteOffset => UiLanguage.English ? "Start offset" : "起始偏移";
    internal static string Bytes(object? value0) => UiLanguage.English ? $"{value0:N0} bytes" : $"{value0:N0} 字节";
    internal static string LogicalSector => UiLanguage.English ? "Logical sector" : "逻辑扇区";
    internal static string DriveAtScan => UiLanguage.English ? "Drive at scan" : "检测时盘符";
    internal static string Letter(object? value0) => UiLanguage.English ? $"Drive {value0}:" : $"Windows 盘符 {value0}:";
    internal static string LetterUnknown =>
        UiLanguage.English ?
            "No drive letter reported by Windows" :
            "Windows 未报告盘符";
    internal static string DiskGuid => UiLanguage.English ? "Disk GUID" : "磁盘 GUID";
    internal static string PartitionGuid => UiLanguage.English ? "Partition GUID" : "分区 GUID";
    internal static string HardwareId => UiLanguage.English ? "Hardware ID" : "硬件标识";
    internal static string HardwareAvailable =>
        UiLanguage.English ?
            "Used only for this check. No device serial number is saved." :
            "可用于本次核对，程序不保存设备序列号";
    internal static string HardwareUnavailable =>
        UiLanguage.English ?
            "Windows did not provide a hardware ID for the extra identity check." :
            "Windows 未提供，无法额外核对硬件标识";
    internal static string CheckIdentity =>
        UiLanguage.English ?
            "The list shows the first eight characters of the partition GUID. The full identifier and layout are checked again before reading. Cancel the Windows prompt if the device looks wrong." :
            "列表显示分区 GUID 的前八位。读取前会复查完整标识和磁盘布局。若设备与预期不符，请取消 Windows 确认。";
    internal static string Close => UiLanguage.English ? "Close" : "关闭";
    internal static string ScanUpdated => UiLanguage.English ? "Device list updated." : "设备清单已更新。";
    internal static string SelectImage =>
        UiLanguage.English ?
            "Select an image or all the parts of a split DMG" :
            "选择一个镜像，或同时选中同一套分段 DMG 的全部文件";
    internal static string ImageFilter =>
        UiLanguage.English ?
            "Disk images|*.apfs;*.img;*.raw;*.dd;*.dmg;*.dmgpart;*.sparseimage;*.bin|Mac disk images|*.dmg;*.dmgpart;*.sparseimage|All files|*.*" :
            "磁盘镜像|*.apfs;*.img;*.raw;*.dd;*.dmg;*.dmgpart;*.sparseimage;*.bin|Mac 磁盘映像|*.dmg;*.dmgpart;*.sparseimage|所有文件|*.*";
    internal static string UnmountFirst =>
        UiLanguage.English ?
            "Disconnect the current read-only drive first." :
            "请先卸载正在使用的只读盘。";
    internal static string BundlePicker =>
        UiLanguage.English ?
            "Choose a folder ending in .sparsebundle" :
            "选择以 .sparsebundle 结尾的文件夹";
    internal static string NeedBundle =>
        UiLanguage.English ?
            "Select the .sparsebundle folder containing Info.plist and bands." :
            "请选择 .sparsebundle 文件夹本身，里面应有 Info.plist 和 bands。";
    internal static string OpeningDevice => UiLanguage.English ? "Open physical disk read-only" : "只读打开物理盘";
    internal static string ConfirmHelper =>
        UiLanguage.English ?
            "Checking the device. Review the read-only helper in the Windows security prompt." :
            "正在核对设备。请在 Windows 安全窗口中确认读取助手。";
    internal static string OpeningImage => UiLanguage.English ? "Open disk image" : "打开磁盘镜像";
    internal static string CheckingLayout =>
        UiLanguage.English ?
            "Identifying the container and checking the partition table." :
            "正在识别容器并检查分区表。";
    internal static string NewSourceStopped => UiLanguage.English ? "Stopped reading the new source." : "新来源已停止读取。";
    internal static string CompactSummary(ulong version,int files)=>UiLanguage.English ?
        $"Version {version}  ·  {files:N0} {(files==1?"file":"files")}" : $"版本 {version}  ·  {files:N0} 个文件";
    internal static string VolumeSummary(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"{value0:N0} {(value0 is 1?"file":"files")}  ·  {value1:N0} {(value1 is 1?"folder":"folders")}  ·  Version {value2}" :
            $"{value0:N0} 个文件  ·  {value1:N0} 个文件夹  ·  版本 {value2}";
    internal static string ReadStopped => UiLanguage.English ? "Reading stopped" : "读取已停止";
    internal static string SourceChanged =>
        UiLanguage.English ?
            "The source disconnected or changed. Close it, check the device and reopen the source." :
            "来源已断开或内容发生变化。请关闭当前来源，确认设备后重新打开。";
    public static string ReadOnlyTitle =>
        UiLanguage.English ?
            "APFS Reader  ·  Read-only drive" :
            "APFS Reader  ·  只读盘";
    internal static string ClosingBusy =>
        UiLanguage.English ?
            "Please wait for the operation to stop before closing." :
            "正在停止操作，请稍后再关闭。";
    internal static string SourceBusy =>
        UiLanguage.English ?
            "Please wait for the source operation to finish before closing." :
            "正在处理来源，请稍后再关闭。";
}

namespace Apfs.Desktop;

public static partial class VolumeText
{
    internal static string ChoosePartition => UiLanguage.English ? "Choose an APFS partition" : "选择 APFS 分区";
    internal static string VerifiedPartitions =>
        UiLanguage.English ?
            "Only partitions with verified identifiers and ranges appear here." :
            "仅列出分区标识和范围通过核对的 APFS 分区。";
    internal static string PartitionInfo(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"{value0}   ·   {value1}   ·   Offset {value2:N0}" :
            $"{value0}   ·   {value1}   ·   偏移 {value2:N0}";
    internal static string Inspect => UiLanguage.English ? "Inspect APFS container" : "检查 APFS 容器";
    internal static string Inspecting =>
        UiLanguage.English ?
            "Checking the checkpoint and object map." :
            "正在核对检查点与对象映射。";
    internal static string Unavailable => UiLanguage.English ? "Unavailable  ·  " : "不可打开  ·  ";
    internal static string VolumeOption(object? value0,object? value1,object? value2,object? value3,object? value4) =>
        UiLanguage.English ?
            $"{value0}  {value1:D}  Version {value2}  {value3}  Files {value4:N0}" :
            $"{value0}  {value1:D}  版本 {value2}  {value3}  {value4:N0} 个文件";
    internal static string Name => UiLanguage.English ? "Volume name" : "卷名";
    internal static string Uuid => UiLanguage.English ? "Volume UUID" : "卷 UUID";
    internal static string ObjectId => UiLanguage.English ? "Volume object ID" : "卷对象 ID";
    internal static string Updated => UiLanguage.English ? "Updated" : "更新时间";
    internal static string Version => UiLanguage.English ? "Volume version" : "卷版本";
    internal static string VolumeSummary(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"{value0}  ·  {value1}  ·  Files {value2:N0}" :
            $"{value0}  ·  {value1}  ·  {value2:N0} 个文件";
    internal static string ChooseVolume => UiLanguage.English ? "Choose an APFS volume" : "选择 APFS 卷";
    internal static string VolumeHint(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Checkpoint {value0} contains {value1} volumes. For matching names, compare the UUID and update time." :
            $"检查点 {value0} 有 {value1} 个卷。遇到同名卷，请核对卷 UUID 和更新时间。";
    internal static string Filter => UiLanguage.English ? "Filter options" : "筛选可选项";
    internal static string FilterHint =>
        UiLanguage.English ?
            "Filter by volume name, UUID, version or date" :
            "按卷名、UUID、版本号或日期筛选";
    internal static string Continue => UiLanguage.English ? "Continue" : "继续";
    internal static string NoMatch => UiLanguage.English ? "No matches. Try another filter." : "没有匹配项，请修改筛选条件。";
    internal static string Matches(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0:N0} of {value1:N0} matches" :
            $"匹配 {value0:N0} 项，共 {value1:N0} 项";
    internal static string Stopped => UiLanguage.English ? "Reading stopped. Reopen the source." : "来源已停止读取，请重新打开。";
    internal static string ReadFailed => UiLanguage.English ? "This volume is unavailable" : "暂时无法读取此卷";
    internal static string NoPassword =>
        UiLanguage.English ?
            "Disk settings are unchanged. The app will never request the volume password." :
            "没有修改任何磁盘设置，也不会请求卷密码。";
    internal static string Back => UiLanguage.English ? "Back to volumes" : "返回选卷";
    internal static string None => UiLanguage.English ? "No volume available" : "没有可打开的卷";
    internal static string ContainerEmpty =>
        UiLanguage.English ?
            "No APFS volumes could be listed in this container." :
            "容器中没有可列出的 APFS 卷。";
    internal static string VolumeStatus => UiLanguage.English ? "Select a volume status" : "选择卷状态";
    internal static string VersionSummary(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}  ·  Volume version {value1}" :
            $"{value0}  ·  卷版本 {value1}";
    internal static string Snapshots(object? value0) =>
        UiLanguage.English ?
            $"This volume contains {value0:N0} APFS snapshots." :
            $"此卷保留了 {value0:N0} 个 APFS 快照。";
    internal static string SeeSnapshots => UiLanguage.English ? "View snapshots" : "查看快照";
    internal static string OpenVersion => UiLanguage.English ? "Open this version" : "打开这一版";
    internal static string ReadSnapshots => UiLanguage.English ? "Read APFS snapshots" : "读取 APFS 快照";
    internal static string CheckSnapshots =>
        UiLanguage.English ?
            "Checking snapshot names and versions." :
            "核对快照名称与版本号。";
    internal static string ChooseSnapshot => UiLanguage.English ? "Choose a snapshot" : "选择卷快照";
    internal static string SnapshotOrder =>
        UiLanguage.English ?
            "Named snapshots on this volume appear newest first." :
            "以下为保存在此卷中的具名快照，按版本从新到旧排列。";
    internal static string ReadSnapshot => UiLanguage.English ? "Read snapshot" : "读取快照";
    internal static string CheckpointIntro(object? value0) =>
        UiLanguage.English ?
            $"You are about to view checkpoint {value0}." :
            $"你将查看检查点 {value0}。";
    internal static string Past => UiLanguage.English ? "This is a historical checkpoint" : "这是历史检查点";
    internal static string PastRisk =>
        UiLanguage.English ?
            "Blocks used by older files may have been reused. Check the contents against another copy or a saved hash." :
            "旧文件指向的数据块可能已被复用。请用另一份副本或旧哈希确认文件内容。";
    internal static string BrowsePast => UiLanguage.English ? "Browse older index" : "浏览历史目录";
    internal static string Building => UiLanguage.English ? "Building read-only index" : "建立只读目录";
    internal static string IndexOnly =>
        UiLanguage.English ?
            "   ·   Checking the index and file extents. Full contents are unverified." :
            "   ·   仅检查目录和文件区段，尚未校验全部内容。";
    internal static string InvalidIndex => UiLanguage.English ? "Index check failed" : "目录未通过检查";
    internal static string OtherOptions =>
        UiLanguage.English ?
            "You can inspect another version. File contents may have changed since an older checkpoint." :
            "可以检查其他历史版本。旧检查点的文件内容可能已经变化。";
    internal static string SeeOthers => UiLanguage.English ? "Other versions" : "查看其他版本";
    internal static string ChooseCheckpoint => UiLanguage.English ? "Choose a container checkpoint" : "选择容器检查点";
    internal static string CheckpointHint =>
        UiLanguage.English ?
            "Checkpoints record versions of the index. Older blocks may now belong to other files. You can select an APFS snapshot next if one is available." :
            "容器检查点记录索引版本。历史检查点中的数据块未必仍由原文件占用。卷中如有 APFS 快照，下一步可单独选择。";
    internal static string CheckpointSummary(object? value0,object? value1) =>
        UiLanguage.English ?
            $"Version {value0}    ·    Volumes {value1}    ·    " :
            $"版本 {value0}    ·    {value1} 个卷    ·    ";
    internal static string Latest => UiLanguage.English ? "Latest candidate" : "最新候选";
    internal static string Historical => UiLanguage.English ? "Historical checkpoint" : "历史检查点";
    internal static string EjectBeforeVersion =>
        UiLanguage.English ?
            "Disconnect the current drive before switching versions." :
            "请先卸载当前盘符，再切换版本。";
    internal static string Versions => UiLanguage.English ? "Volumes and versions" : "卷与版本";
    internal static string SingleCheckpoint =>
        UiLanguage.English ?
            "Only one checkpoint was recognized on this partition. No other APFS snapshots are available." :
            "此分区只有一个可识别的检查点，且没有保存其他 APFS 卷快照。";
}

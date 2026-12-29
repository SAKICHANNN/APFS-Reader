namespace Apfs.Desktop;

public static partial class VolumeText
{
    internal static string AllTypes => UiLanguage.English ? "All types" : "全部类型";
    internal static string Photos => UiLanguage.English ? "Photos and RAW" : "照片与 RAW";
    internal static string Video => UiLanguage.English ? "Videos" : "视频";
    internal static string Audio => UiLanguage.English ? "Audio" : "音频";
    internal static string Documents => UiLanguage.English ? "Documents" : "文档";
    internal static string Folders => UiLanguage.English ? "Folders" : "文件夹";
    internal static string Unreadable => UiLanguage.English ? "Unreadable" : "不可读项";
    internal static string Renamed => UiLanguage.English ? "Renamed" : "名称已转换";
    internal static string Gaps => UiLanguage.English ? "Incomplete" : "目录有缺口";
    internal static string Paths => UiLanguage.English ? "Multiple paths" : "多个路径";
    internal static string Links => UiLanguage.English ? "Link count" : "链接数不同";
    internal static string Identity => UiLanguage.English ? "Names and IDs" : "名称与归属";
    internal static string Conflicts => UiLanguage.English ? "Conflicts" : "分配冲突";
    internal static string CannotVerify => UiLanguage.English ? "Cannot check allocations" : "无法核对分配表";
    internal static string MapMissing =>
        UiLanguage.English ?
            "No allocation map was found for this checkpoint." :
            "未找到此检查点的分配表。";
    internal static string BoundedCheck => UiLanguage.English ? "Check with a limit" : "可限额核对分配表";
    internal static string BudgetInfo =>
        UiLanguage.English ?
            "Estimate the bitmap size first. Stop if the metadata exceeds 512 MiB." :
            "先计算所需位图。管理数据超过 512 MiB 时停止。";
    internal static string Bounded => UiLanguage.English ? "Check with limit…" : "限额核对…";
    internal static string NotChecked => UiLanguage.English ? "Allocations unchecked" : "分配表尚未核对";
    internal static string ExtraRead(object? value0) =>
        UiLanguage.English ?
            $"Read up to {value0} of additional metadata" :
            $"最多额外读取 {value0} 管理数据";
    internal static string MapPassed => UiLanguage.English ? "Allocation records agree" : "分配记录相符";
    internal static string MapFailed => UiLanguage.English ? "Allocation records differ" : "分配记录存在差异";
    internal static string CheckIncomplete => UiLanguage.English ? "Check incomplete" : "核对未完成";
    internal static string FreeBlocks(object? value0) =>
        UiLanguage.English ?
            $"Index refers to {value0:N0} blocks marked free" :
            $"索引引用的 {value0:N0} 个块标为空闲";
    internal static string ExtraBlocked(object? value0) =>
        UiLanguage.English ?
            $". Additional streams blocked {value0:N0}" :
            $"，另有 {value0:N0} 个数据流已拦截";
    internal static string Blocked(object? value0) =>
        UiLanguage.English ?
            $"Blocked streams with conflicts {value0:N0}" :
            $"已拦截 {value0:N0} 个有冲突的数据流";
    internal static string Compared(object? value0) =>
        UiLanguage.English ?
            $"Compared {value0:N0} streams. Contents unchecked." :
            $"已对照 {value0:N0} 个数据流，未核对文件内容";
    internal static string SeeConflict => UiLanguage.English ? "Show conflicts" : "查看冲突项";
    internal static string Recheck => UiLanguage.English ? "Check again…" : "再次核对…";
    internal static string EjectBeforeCheck =>
        UiLanguage.English ?
            "Disconnect the drive in this app before checking allocations." :
            "请先卸载本程序的盘符，再核对分配表。";
    internal static string Volume => UiLanguage.English ? "Volume" : "卷";
    internal static string Checkpoint => UiLanguage.English ? "Checkpoint" : "检查点";
    internal static string Coverage => UiLanguage.English ? "Scope" : "范围";
    internal static string Chunks(object? value0) =>
        UiLanguage.English ?
            $"Block groups {value0:N0}" :
            $"{value0:N0} 个块组";
    internal static string Limit => UiLanguage.English ? "Metadata limit" : "管理数据上限";
    internal static string MapScope =>
        UiLanguage.English ?
            "This read-only check covers free space, blocks used by the index, file extents and source stability. Check file contents separately." :
            "将只读核对容器空闲量、索引引用的块、本卷文件区段和来源稳定性。文件内容需另行核对。";
    internal static string MapAction =>
        UiLanguage.English ?
            "Streams with blocks marked free will become unavailable here. Repeat the check after switching volumes or reopening the source." :
            "若位图把文件使用的块标为空闲，本次视图将停止提供相应数据流。换卷或重新打开来源后需重新核对。";
    internal static string Maximum(object? value0) =>
        UiLanguage.English ?
            $"Reading a bitmap for every block group would require {value0}." :
            $"若每个块组都有位图，核对需读取 {value0}。";
    internal static string BudgetPolicy =>
        UiLanguage.English ?
            "The check starts with the index to count the bitmaps. If they exceed 512 MiB, it stops before reading them and keeps your current results." :
            "先核对索引，按实际位图数量计算。若合计超过 512 MiB，将在读取块组位图前停止，保留当前结果。";
    internal static string CheckpointScope =>
        UiLanguage.English ?
            "This check uses the selected container checkpoint. Verify historical file contents separately." :
            "此处以所选容器检查点为准，不能据此确认历史文件仍为原来的内容。";
    internal static string MapClose =>
        UiLanguage.English ?
            "The list results will close if allocations fail verification. Saved reports are unaffected." :
            "如分配表未通过核对，当前清单结果会关闭。已另存的报告不受影响。";
    internal static string SaveComparison =>
        UiLanguage.English ?
            "Save your report before checking allocations again. You will need to repeat the version comparison." :
            "重新核对分配表后需重新进行版本对照。若要保留本次对照记录，请先保存报告。";
    internal static string SaveLocal =>
        UiLanguage.English ?
            "Save any reports you need. The allocation check will close the results for local copies." :
            "分配表核对后会关闭本地副本核对结果，请先保存需要的报告。";
    internal static string CheckLimited => UiLanguage.English ? "Check allocations with a limit" : "限额核对分配表";
    internal static string Check => UiLanguage.English ? "Check allocations" : "核对分配表";
    internal static string Cancel => UiLanguage.English ? "Cancel" : "取消";
    internal static string Begin => UiLanguage.English ? "Start check" : "开始核对";
    internal static string Checking => UiLanguage.English ? "Checking allocations" : "正在核对分配表";
    internal static string CheckMetadata => UiLanguage.English ? "Checking the checkpoint and metadata" : "核对检查点与管理区域";
    internal static string LimitReached => UiLanguage.English ? "Check limit reached" : "已达核对上限";
    internal static string Required => UiLanguage.English ? "Total required" : "所需总量";
    internal static string ReadAmount => UiLanguage.English ? "Read so far" : "实际读取";
    internal static string OverBudget =>
        UiLanguage.English ?
            "Stopped before reading the block group bitmaps. No new allocation result is available. Existing read restrictions still apply." :
            "已在读取块组位图前停止。此次没有得出分配表核对结果，原有读取限制保持不变。";
    internal static string ContinueBrowse =>
        UiLanguage.English ?
            "You can keep browsing. Use a trusted original or hash to verify file contents." :
            "可以继续浏览。判断文件内容是否完整，请用可信的原件或摘要核对。";
}

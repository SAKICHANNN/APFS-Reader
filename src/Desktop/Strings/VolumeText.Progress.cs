namespace Apfs.Desktop;

public static partial class VolumeText
{
    internal static string OldLetter(object? value0) =>
        UiLanguage.English ?
            $"Windows reported drive {value0}: during the scan. It may have changed." :
            $"检测时 Windows 盘符为 {value0}:，之后可能变化。";
    internal static string UnknownLetter =>
        UiLanguage.English ?
            "Windows did not report an existing drive letter during the scan." :
            "检测时 Windows 未报告已有盘符。";
    internal static string DirectRead =>
        UiLanguage.English ?
            "This app reads the physical partition directly and mounts a separate read-only drive. Other programs may still write to the source." :
            "本程序直接读取物理分区，挂载会另建只读盘符。其他程序仍可能写入源盘。";
    internal static string Skipped =>
        UiLanguage.English ?
            "Windows reported these APFS partitions, but they are unavailable. Numbers may change when you reconnect a disk." :
            "本次检测中，Windows 报告的以下 APFS 分区未开放。编号仅供查看，重新接入后可能变化。";
    internal static string NoFormat =>
        UiLanguage.English ?
            "Check the connection and scan again. If Windows offers to set up the disk, do not initialize or format it." :
            "请确认连接后重新检测。若 Windows 提示设置磁盘，不要初始化或格式化。";
    internal static string SkippedCount(object? value0) =>
        UiLanguage.English ?
            $"  ·  {value0} items" :
            $"  ·  {value0} 项";
    internal static string MoreSkipped(object? value0) =>
        UiLanguage.English ?
            $"\n{value0} more. Use apfs list to see all numbers." :
            $"\n另有 {value0} 项，可用命令 apfs list 查看全部编号。";
    internal static string SkippedTitle => UiLanguage.English ? "Unavailable APFS partitions" : "未开放的 APFS 分区";
    internal static string HoursLeft(object? value0) => UiLanguage.English ? $"{value0:N0} h" : $"{value0:N0} 小时";
    internal static string MinutesLeft(object? value0) => UiLanguage.English ? $"{value0} min" : $"{value0} 分钟";
    internal static string TimeLeft(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0} h {value1} min" :
            $"{value0} 小时 {value1} 分钟";
    internal static string SavingIndex =>
        UiLanguage.English ?
            "Saving and checking the local support file. Keep the disk connected." :
            "正在保存并复核本机辅助文件。请保持连接。";
    internal static string ValidatingIndex =>
        UiLanguage.English ?
            "Both reads finished. Checking the local support file. Keep the disk connected." :
            "已完成两遍读取，正在核对本机辅助文件。请保持连接。";
    internal static string CheckingIndex =>
        UiLanguage.English ?
            "Checking the local support file. Keep the disk connected." :
            "正在核对本机辅助文件。请保持连接。";
    internal static string FinalCheck =>
        UiLanguage.English ?
            "Both reads finished. Final checks in progress. Keep the disk connected." :
            "两遍读取已结束，正在做最后核对。请保持连接。";
    internal static string FirstRead => UiLanguage.English ? "First pass" : "第 1 遍读取";
    internal static string Compare => UiLanguage.English ? "Second pass" : "第 2 遍核对";
    internal static string TotalProgress(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0}  ·  Total read progress {value1:0.0}%" :
            $"{value0}  ·  总读取进度 {value1:0.0}%";
    internal static string Stalled =>
        UiLanguage.English ?
            ". Waiting for the drive. Keep it connected." :
            "。正在等待硬盘响应，请勿拔线。";
    internal static string Rate(object? value0) => UiLanguage.English ? $"  ·  {value0}/s, " : $"  ·  {value0}/秒，";
    internal static string LessMinute => UiLanguage.English ? "under a minute left to read" : "预计不到 1 分钟读完";
    internal static string Estimated => UiLanguage.English ? "estimated reading time left " : "预计还要读 ";
    internal static string KeepConnected => UiLanguage.English ? ". Keep the disk connected." : "。请保持连接。";
    internal static string Used => UiLanguage.English ? "Used  " : "已用  ";
    internal static string SharedFree => UiLanguage.English ? "Shared free  " : "共享空闲  ";
    internal static string AlmostFull => UiLanguage.English ? "Used >99.9%" : "已用 >99.9%";
    internal static string AlmostEmpty => UiLanguage.English ? "Used <0.1%" : "已用 <0.1%";
    internal static string UsedLabel(object? value0) => UiLanguage.English ? $"Used {value0:P1}" : $"已用 {value0:P1}";
    internal static string SpaceBytes(object? value0,object? value1,object? value2) =>
        UiLanguage.English ?
            $"Container {value0:N0} bytes, used {value1:N0} bytes, free {value2:N0} bytes." :
            $"容器总计 {value0:N0} 字节，已用 {value1:N0} 字节，空闲 {value2:N0} 字节。";
}

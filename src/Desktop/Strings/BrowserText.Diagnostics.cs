namespace Apfs.Desktop;

public static partial class BrowserText
{
    internal static string ClipboardBusy =>
        UiLanguage.English ?
            "The clipboard is busy. Try again in a moment." :
            "剪贴板正忙，请稍后重试。";
    internal static string Canceled => UiLanguage.English ? "Canceled." : "操作已取消。";
    internal static string FinishFirst => UiLanguage.English ? "Finish the current operation first." : "请先结束当前操作。";
    internal static string Acknowledge => UiLanguage.English ? "OK" : "知道了";
    internal static string Stopping => UiLanguage.English ? "Stopping…" : "正在停止…";
    internal static string Incomplete => UiLanguage.English ? "Operation incomplete" : "操作没有完成";
    internal static string Cancel => UiLanguage.English ? "Cancel" : "取消";
    internal static string Processed(object? value0) =>
        UiLanguage.English ?
            $"Processed {value0:N0}" :
            $"已处理 {value0:N0} 项";
    internal static string Elapsed => UiLanguage.English ? "Elapsed " : "已用时 ";
    internal static string Continue => UiLanguage.English ? "Continue" : "继续";
    internal static string Filter => UiLanguage.English ? "Filter options" : "筛选可选项";
    internal static string FilterPrompt => UiLanguage.English ? "Filter by name, version or date" : "按名称、版本号或日期筛选";
    internal static string Total(object? value0) => UiLanguage.English ? $"Total {value0:N0}" : $"共 {value0:N0} 项";
    internal static string FilterEmpty => UiLanguage.English ? "No matches. Try another filter." : "没有匹配项，请修改筛选条件。";
    internal static string Matches(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0:N0} of {value1:N0} matches" :
            $"匹配 {value0:N0} 项，共 {value1:N0} 项";
    internal static string CheckApp => UiLanguage.English ? "Check components" : "检查本机组件";
    internal static string CheckAppHint =>
        UiLanguage.English ?
            "Checking the sample and app components without accessing physical disks." :
            "正在检查内置示例和程序组件，不会访问物理磁盘。";
    internal static string MountMissing =>
        UiLanguage.English ?
            "Browse and copy available. Mounting needs WinFsp." :
            "可浏览和复制，挂载缺少依赖";
    internal static string CheckPassed => UiLanguage.English ? "All checks passed" : "组件检查通过";
    internal static string CheckFailed => UiLanguage.English ? "Some components are unavailable" : "部分组件未就绪";
    internal static string Version => UiLanguage.English ? "Version" : "版本";
    internal static string Runtime => UiLanguage.English ? "Runtime" : "运行库";
    internal static string Sample => UiLanguage.English ? "Sample" : "内置示例";
    internal static string SampleResult(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0:N0} files  ·  {value1}  ·  Both reads match the reference" :
            $"{value0:N0} 个文件  ·  {value1}  ·  两次读取均与原文相符";
    internal static string Samples => UiLanguage.English ? "Decoder samples" : "解码样本";
    internal static string MatchesSample(object? value0,object? value1) =>
        UiLanguage.English ?
            $"{value0} of {value1} match the reference" :
            $"{value0} / {value1} 项与原文相符";
    internal static string Helper => UiLanguage.English ? "Device helper" : "设备助手";
    internal static string DigestOk => UiLanguage.English ? "File hash matches" : "文件摘要匹配";
    internal static string WinFspUnavailable =>
        UiLanguage.English ?
            "Missing or incomplete installation" :
            "未安装或缺少配套接口";
    internal static string CheckScope =>
        UiLanguage.English ?
            "This check used no administrator rights or drive letters. Device and mount results appear when you connect a drive." :
            "本次检查没有请求管理员权限，也没有挂载盘符。实际设备连接和挂载结果请以操作时的提示为准。";
}

using System.Windows;
using Apfs.Device;
namespace Apfs.Desktop;

public partial class MainWindow
{
    internal static string PhysicalDriveNotice(Target device)=>
        (device.WindowsDriveLetter is char letter?
            $"检测时 Windows 盘符为 {letter}:，之后可能变化。":"检测时 Windows 未报告已有盘符。")+
        "本程序直接读取物理分区，挂载会另建只读盘符。其他程序仍可能写入源盘。";

    // The dialog is a snapshot of one inventory. It holds no live Target
    // and cannot be used to hand a partition to the privileged helper.
    async void ExplainExclusions(object sender,RoutedEventArgs e)
    {
        if(OverlayOpen || closed || closing || refreshing || exclusions.Count==0)return;
        var rows=exclusions;
        var sections=new List<UIElement>
        {
            Body("本次检测中，Windows 报告的以下 APFS 分区未开放。编号仅供查看，重新接入后可能变化。"),
            Body("请确认连接后重新检测。若 Windows 提示设置磁盘，不要初始化或格式化。")
        };
        foreach(var group in rows.GroupBy(x=>x.Reason))
        {
            var entries=group.Take(16).Select(x=>x.Location).ToArray();
            int count=group.Count();
            sections.Add(Caption(group.First().Description+(count>1?$"  ·  {count} 项":"")));
            sections.Add(Body(string.Join("    /    ",entries)+(count>entries.Length?
                $"\n另有 {count-entries.Length} 项，可用命令 apfs list 查看全部编号。":"")));
        }
        await Ask("未开放的 APFS 分区","\uE946",sections);
    }
}

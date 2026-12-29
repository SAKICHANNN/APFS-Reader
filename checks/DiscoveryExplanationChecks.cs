using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Device;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task DiscoveryExplanationChecks()
    {
        // Inject only synthetic results. Never initialize or refresh Windows
        // discovery, and never click the physical disk's "只读打开" action.
        var available=new Target(7,2,"Synthetic Archive SSD","USB",512,4_000_000_000_000,1048576,2_000_000_000_000,
            new("790378e9-b4df-4689-98de-52f29002c3d8"),new("f4238364-2580-46b8-b0a5-bb9997672f02"));
        available.Validate();
        var skipped=Enum.GetValues<DiscoverySkipReason>().Select((reason,i)=>
            reason==DiscoverySkipReason.DiskNumberMissing?new SkippedPartition(null,null,reason):
            new SkippedPartition(72+i,31+i,reason)).ToArray();
        const string blocked="检测到的 APFS 分区暂不可打开";
        static void NoTargets()
        {
            Need(w.Reader==null && w.Devices.Children.Count==0 && !w.OpenDevice.IsVisible &&
                !w.OpenDevice.IsEnabled && !w.DeviceInfo.IsVisible && !w.DeviceInfo.IsEnabled &&
                !w.DevicePartition.IsVisible,"excluded partitions are never actionable");
        }
        static async Task Explain(SkippedPartition[] expected,bool compact)
        {
            Need(w.DeviceExclusions.IsVisible && w.DeviceExclusions.IsEnabled &&
                w.DeviceExclusions.Content?.ToString()==$"未开放 {expected.Length} 项","current excluded count");
            Click(w.DeviceExclusions);await Dialog("未开放的 APFS 分区");
            var values=Rendered<TextBox>(w.ModalContent).Where(t=>t.IsVisible).ToArray();
            var text=string.Join("\n",Rendered<TextBlock>(w.ModalContent).Where(t=>t.IsVisible)
                .Select(t=>t.Text).Concat(values.Select(t=>t.Text)));
            Need(w.Reader==null && values.All(t=>t.IsReadOnly) &&
                !Rendered<Button>(w.ModalContent).Any(b=>b.IsVisible) &&
                w.ModalButtons.Children.OfType<Button>().ToArray() is [{Content:"知道了",IsEnabled:true}],
                "explanations are read-only with only an acknowledgement");
            Need(text.Contains("仅供查看") && text.Contains("不要初始化或格式化") && text.Contains("重新检测"),
                "safe next steps for excluded APFS partitions");
            foreach(var item in expected)
            {
                Need(!string.IsNullOrWhiteSpace(item.Description) && text.Contains(item.Description),
                    $"visible exclusion reason {item.Reason}");
                if(item.DiskNumber is int d && item.PartitionNumber is int p)
                    Need(text.Contains($"磁盘 {d}") && text.Contains($"分区 {p}"),$"partition identity {d}/{p}");
            }
            if(compact)
            {
                await Snap("device-exclusions");
                await Smallest("device-exclusions",w.DialogViewport,w.ModalButtons,w.Dismiss);
            }
            else Need(!text.Contains("磁盘 72"),"no stale exclusions after a new discovery");
            Action("知道了");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(!w.Veil.IsVisible && w.Reader==null,"dismiss without opening a source");
        }

        w.ShowDevices([]);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        NoTargets();
        Need(!w.DeviceExclusions.IsVisible && w.EmptyDevices.Text=="没有检测到 APFS 分区","empty discovery");
        w.ShowDevices([],skipped:skipped);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        NoTargets();
        Need(w.DeviceName.IsVisible && w.DeviceName.Text==blocked,"all excluded differs from no APFS partitions");
        await Smallest("device-all-excluded",w.DeviceName,w.DeviceExclusions,w.DeviceRefresh);
        await Explain(skipped,true);
        NoTargets();

        SkippedPartition[] offline=[new(95,17,DiscoverySkipReason.DiskOffline)];
        w.ShowDevices([available],skipped:offline);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var choice=w.Devices.Children.OfType<Button>().Single();
        Need(choice.DataContext is Target t && t==available && choice.IsVisible,"only the eligible target is selectable");
        Click(choice);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.Reader==null && w.OpenDevice.IsVisible && w.OpenDevice.IsEnabled && w.DeviceInfo.IsEnabled &&
            w.DeviceName.Text==available.Model,"selecting an eligible partition does not open it");
        await Smallest("device-mixed-exclusions",w.DeviceExclusions,w.OpenDevice,w.DeviceInfo);
        await Explain(offline,false);
        Need(w.DeviceName.Text==available.Model && w.OpenDevice.IsEnabled,"explanation preserves the selected target");

        w.ShowDevices([],"WMI synthetic failure");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        NoTargets();
        Need(w.EmptyDevices.IsVisible && w.EmptyDevices.Text=="设备清单不可用" && !w.DeviceExclusions.IsVisible &&
            w.DeviceName.Text!=blocked,"failed discovery clears previous exclusions and selection");
        w.ShowDevices([],skipped:offline);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.DeviceExclusions.IsVisible,"new discovery clears failure");
        w.ShowDevices([]);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        NoTargets();
        Need(w.EmptyDevices.Text=="没有检测到 APFS 分区" && !w.DeviceExclusions.IsVisible &&
            w.DeviceName.Text!=blocked,"empty discovery clears all excluded state");
        Console.WriteLine("PASS  synthetic APFS exclusions, read-only explanation, mixed list, compact layout and reset");
    }
}

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task DeviceChoiceChecks()
    {
        var a=new Target(7,2,"Archive Photography External SSD","USB",512,4_000_000_000_000,1048576,2_000_000_000_000,
            new("790378e9-b4df-4689-98de-52f29002c3d8"),new("f4238364-2580-46b8-b0a5-bb9997672f02"));
        var b=a with{DiskNumber=65535,PartitionNumber=16384,Size=1_500_000_000_000,WindowsDriveLetter='F',
            DiskId=new("6713a398-07c2-465f-a700-532c55200293"),PartitionId=new("723a9854-63d5-4a61-8dbe-a89b40c8061f")};
        var sameDisk=a with{PartitionNumber=3,Size=999_936_000_000,Offset=a.Offset+a.Size,
            PartitionId=new("3251dede-235e-4487-a93d-d78727154009")};
        a.Validate();b.Validate();sameDisk.Validate();
        static Button Row(int n)=>(Button)w.Devices.Children[n];
        static void VerifyLine(int index,Target t)
        {
            var button=Row(index);
            var lines=((StackPanel)button.Content).Children.OfType<Viewbox>().ToArray();
            string id=t.PartitionId.ToString("N")[..8].ToUpperInvariant();
            string name=AutomationProperties.GetName(button);
            Need(button.TabIndex==index && button.IsTabStop && button.Focusable && button.IsEnabled &&
                name.Contains(t.Model) && name.Contains(Display.Size(t.Size)) && name.Contains(id),"keyboard order and spoken identity");
            Need(lines.Length==2 && lines.All(l=>l.IsVisible && l.ActualWidth>0 && l.ActualHeight>10 &&
                l.ActualWidth<=button.ActualWidth-2),"fit identifying fields");
            Need(((TextBlock)lines[0].Child).Text==$"磁盘 {t.DiskNumber} · 分区 {t.PartitionNumber}" &&
                ((TextBlock)lines[1].Child).Text==$"{Display.Size(t.Size)}  ·  {id}","visible identity");
        }
        static void Move(int from,Key key,UIElement to)
        {
            InputKey(Row(from),key);
            Need(to.IsKeyboardFocused || FocusManager.GetFocusedElement(w)==to,$"move {from} {key} to target");
        }
        static async Task Render(string name)
        {
            await Snap(name);await Snap(name+"-150",1.5);await Snap(name+"-200",2);
        }
        w.ShowDevices([]);
        w.ShowDevices([a,sameDisk,b]);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.Reader==null && !w.OpenDevice.IsVisible && !w.DevicePartition.IsVisible,"no implicit choice");
        VerifyLine(0,a);VerifyLine(1,sameDisk);VerifyLine(2,b);
        await Snap("device-identities");
        Move(0,Key.Down,Row(1));Move(1,Key.End,Row(2));Move(2,Key.Up,Row(1));Move(1,Key.Home,Row(0));
        Need(!w.OpenDevice.IsEnabled && w.Reader==null,"focus alone cannot select or open");
        Move(0,Key.End,Row(2));InputKey(Row(2),Key.Enter);
        Need(w.DeviceSpecs.Text.Contains("磁盘 65535") && w.DeviceSpecs.Text.Contains("分区 16384") &&
            w.DevicePartition.Text.Contains("723A9854") && w.DevicePartition.Text.Contains(Display.Size(b.Size)) &&
            w.DeviceNote.Text.Contains("管理员") && w.OpenDevice.IsEnabled && w.Reader==null &&
            AutomationProperties.GetItemStatus(Row(2))=="已选中","enter selects the exact device without opening");
        Move(2,Key.Right,w.DeviceInfo);
        Need(w.DeviceBadge.Text.Contains("Windows 盘符 F:") && w.DeviceNote.Text.Contains("仍可能写入") &&
            AutomationProperties.GetName(Row(2)).Contains("Windows 盘符 F:"),"existing Windows letter is not the read-only mount");
        await Render("device-identified");
        Click(w.DeviceInfo);await Dialog("设备详情");
        var values=w.ModalContent.Children.OfType<Border>().Select(x=>x.Child).OfType<Grid>()
            .SelectMany(g=>g.Children.OfType<TextBox>()).Select(x=>x.Text).ToArray();
        Need(values.Contains(b.DiskId.ToString()) && values.Contains(b.PartitionId.ToString()) &&
            w.ModalContent.Children.OfType<TextBlock>().Any(t=>t.Text.Contains("UAC")),"complete IDs and elevation explanation");
        Need(values.Contains("Windows 盘符 F:") && w.ModalContent.Children.OfType<TextBlock>().Any(t=>
            t.Text.Contains("另建只读盘符") && t.Text.Contains("其他程序仍可能写入")),"Windows assignment and physical access are distinct");
        await Snap("device-identity-details");
        InputKey(w,Key.Escape);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        double oldW=w.MinWidth,oldH=w.MinHeight;
        try
        {
            w.MinWidth=760;w.MinHeight=480;await SetSize(760,480);
            Move(0,Key.End,Row(2));await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            VerifyLine(0,a);VerifyLine(1,sameDisk);VerifyLine(2,b);
            Need(w.DevicePartition.IsVisible && w.OpenDevice.IsVisible && w.DeviceInfo.IsVisible &&
                w.DeviceInfo.TranslatePoint(new Point(0,w.DeviceInfo.ActualHeight),w.HomePage).Y<=w.HomePage.ViewportHeight,
                "compact identity and buttons fit");
            await Render("tiny-device-identified");
            Need(w.HomePage.ScrollableHeight==0,"compact home still fits");
            w.ShowDevices([b with{WindowsDriveLetter='T'},a,sameDisk]);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(w.DeviceBadge.Text.Contains("Windows 盘符 T:") && !w.DeviceBadge.Text.Contains("F:"),
                "refresh shows the new assignment while retaining the same GPT identity");
            Need(w.DevicePartition.Text.Contains("723A9854") && w.OpenDevice.IsEnabled && w.Reader==null &&
                Row(0).IsKeyboardFocused,"identity and focus stable after reorder");
            w.ShowDevices([a,sameDisk]);
            Need(!w.OpenDevice.IsEnabled && !w.DevicePartition.IsVisible && w.Reader==null &&
                w.DeviceRefresh.IsKeyboardFocused,"never follow the next device");
            await Snap("tiny-device-identities");
            w.ShowDevices([a,a with{DiskNumber=55}]);
            InputKey(Row(1),Key.Enter);
            Need(!w.OpenDevice.IsEnabled && w.DeviceInfo.IsEnabled && w.DeviceBadge.Text.Contains("重复") &&
                w.Reader==null,"duplicate IDs cannot open");
            await Snap("tiny-device-duplicate");
            w.ShowDevices([a]);
            Need(!w.OpenDevice.IsEnabled && w.Reader==null,"removing clone does not choose remaining device");
        }
        finally
        {
            w.ShowDevices([]);w.MinWidth=oldW;w.MinHeight=oldH;await SetSize(1190,786);
        }
        await w.OpenImageAsync(System.IO.Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));await w.PendingListing;
        w.ShowDevices([a,sameDisk,b]);
        await CompactBrowser("device-rail");
        Click(w.CloseSource);await Until(()=>w.Reader==null,"close demo after testing device rail");
        w.ShowDevices([]);
        Console.WriteLine("PASS  synthetic device selection, keyboard order, identity, duplicate and removal");
    }
}

using System.Windows;
using System.Windows.Controls;
using Apfs.Device;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static Task Smallest(string name,params FrameworkElement[] visible)=>Smallest(name,null,visible);

    static async Task Smallest(string name,System.Action? click,params FrameworkElement[] visible)
    {
        double width=w.Width,height=w.Height,minW=w.MinWidth,minH=w.MinHeight;
        try
        {
            w.MinWidth=760;w.MinHeight=480;
            await SetSize(760,480);
            foreach(var option in visible.OfType<CheckBox>())option.BringIntoView();
            await Snap("tiny-"+name);
            if(w.BrowserPage.IsVisible && !w.Review.IsVisible && !w.Differences.IsVisible && !w.Offline.IsVisible)
            {
                Need(w.Listing.ActualHeight>=140,$"small list shows rows {name} {w.Listing.ActualHeight}");
                if(w.Devices.Children.Count>1)Need(w.DeviceScroll.ViewportHeight>=((Button)w.Devices.Children[0]).ActualHeight &&
                    w.DeviceScroll.ScrollableHeight>0,
                    "multi-device list scrolls without hiding current source controls");
                Need(w.CloseSource.IsVisible && w.CurrentButton.IsVisible &&
                    w.CloseSource.TranslatePoint(new Point(0,w.CloseSource.ActualHeight),w.LayoutRoot).Y<=
                    w.HelpButton.TranslatePoint(new Point(0,0),w.LayoutRoot).Y+1,"current source actions remain visible");
            }
            var viewport=w.ModalWorkspace.Content switch
            {
                VolumePanel page=>page.Scroll, EntryPanel entry=>entry.Scroll,_=>w.DialogViewport
            };
            if(w.Veil.IsVisible)Need(viewport is {IsVisible:true,ViewportHeight:>=180},"room for active dialog body");
            foreach(var element in visible)
            {
                var bounds=element.TransformToAncestor(w.LayoutRoot)
                    .TransformBounds(new Rect(new Point(),element.RenderSize));
                Need(element.IsVisible && bounds.Left>=-1 && bounds.Top>=-1 &&
                    bounds.Right<=w.LayoutRoot.ActualWidth+1 && bounds.Bottom<=w.LayoutRoot.ActualHeight+1 &&
                    element.ActualHeight>10 && element.ActualWidth>15,$"small {name} {element.Name} {bounds}");
            }
            Console.WriteLine($"small {name} list {w.Listing.ActualHeight:0} header {w.VolumeName.ActualWidth:0} " +
                $"sidebar {w.DeviceScroll.ViewportHeight:0} dialog {viewport?.ViewportHeight:0}");
            click?.Invoke();
        }
        finally
        {
            w.MinWidth=minW;w.MinHeight=minH;
            await SetSize(width,height);
        }
    }
    static async Task CompactHome(Target target)
    {
        var longName=target with{Model="Archive Photography External USB3 Removable Storage 2026",DiskNumber=10000,PartitionNumber=127};
        w.ShowDevices([longName]);Click((Button)w.Devices.Children[0]);
        await Smallest("home",w.RefreshButton,w.DeviceName,w.OpenDevice,w.DeviceInfo,w.HelpButton,w.ImageTile,w.DemoButton,w.BundleButton,w.OpenIndexButton);
        Click(w.DeviceInfo);await Dialog("设备详情");
        await Smallest("info",w.ModalButtons,w.DialogViewport,w.Dismiss);Action("关闭");
        w.ShowDevices([]);
    }

    static Task CompactBrowser(string name)=>Smallest(name,w.MountedPanel.IsVisible?w.MountStatusButton:w.VersionButton,w.Address,w.Search,w.Listing,w.TypeFilter,
        w.CurrentButton,w.CloseSource,w.DetailsButton,w.CopyButton,w.QualityPill.IsVisible?w.QualityPill:w.VolumeSummary,
        w.MountedPanel.IsVisible?w.ExplorerButton:w.AttachButton);
}

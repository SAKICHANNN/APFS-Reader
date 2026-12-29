using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Device;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task EnglishBrowser()
    {
        int scans=0;
        var arguments=UiLanguage.Start(["--lang","en","--demo"],CultureInfo.GetCultureInfo("zh-CN"));
        Need(arguments is ["--demo"] && UiLanguage.English,"English demo keeps the source selection");
        w=new MainWindow
        {
            ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000,InspectDevices=_=>{scans++;throw new InvalidOperationException("Unexpected discovery");}
        };
        w.Show();
        await SetSize(1190,786);
        w.OpenOfflineHome();
        Need(w.DeviceBadge.Text=="Offline" && BrowserText.ItemCount(1)=="1 item" && (string)w.HomeButton.Content=="Devices" &&
            (string)w.DrivesButton.Content=="Drives" && !w.OpenDevice.IsVisible && !w.WatchingDevices,
            "browser opens offline in English");
        await Snap("browser-en-home");
        var target=new Target(8,1,"Archive · 测试盘","USB",512,16L<<30,1<<20,4L<<30,Guid.NewGuid(),Guid.NewGuid());
        w.ShowDevices([target]);
        await SetSize(920,610);
        Need(w.DeviceName.Text.Contains("测试盘") && w.DeviceSpecs.Text.Contains("Disk 8") &&
            w.DeviceSpecs.Text.Contains("Partition 1") && (string)w.OpenDevice.Content=="Open read-only" &&
            w.DeviceNote.Text.Contains("Admin approval"),"physical source model and safety note");
        await Snap("browser-en-device");

        await w.InitializeAsync(arguments);
        await w.PendingListing;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.Reader is {Device:null,Mount:null} && w.Current!=null &&
            w.VolumeName.Text==w.Current.Volume.Name && w.BrowserPage.IsVisible &&
            (string)w.AttachButton.Content=="Mount" && (string)w.CopyButton.Content=="Verified copy to…" &&
            w.Listing.Items.Count==4 && w.ListingTitle.Text=="Root" &&
            AutomationProperties.GetName(w.TypeFilter)=="Filter by type","offline demo and command labels");
        var folder=w.Listing.Items.Cast<FileRow>().Single(row=>row.Entry.Name=="读取测试");
        Need(folder.State=="Folder" && folder.DisplayName==folder.Entry.Name &&
            w.TypeFilter.Items[(int)TypeFilterKind.Folders] is "Folders","folder semantics and exact source name");
        await w.Go(folder.Entry);
        await w.PendingListing;
        var first=w.Listing.Items.Cast<FileRow>().First(row=>row.Entry.Readable);
        w.Listing.SelectedItem=first;
        Need(w.Listing.Items.Count==4 && w.Address.Text==folder.Entry.Path && w.CopyButton.IsEnabled &&
            first.DisplayName==first.Entry.Name && !first.State.Any(c=>c is >= '\u3400' and <= '\u9fff'),
            "translated status, selection, unchanged file name and path");

        foreach(var (width,height) in new[]{(1190,786),(1060,690),(920,610),(900,570),(760,480)})
        {
            w.MinWidth=760;w.MinHeight=480;
            await SetSize(width,height);
            await Snap("browser-en-"+width);
            Need(w.VolumeSummary.Text.Contains("Version 20") &&
                w.VolumeSummary.ToolTip.ToString()!.Contains("4 folders"),"visible version and full counts");
            Need((string)w.ReviewButton.Content=="Hash list" && w.TypeFilter.ActualWidth>=135 &&
                w.ListingTitle.ActualWidth>=58 && w.DeviceScroll.ScrollableHeight<1,"translated actions and visible title");
            var actions=new[]{w.DiffButton,w.LocalButton,w.ReviewButton,w.VolumeInfoButton};
            double edge=w.TypeFilter.TranslatePoint(new Point(w.TypeFilter.ActualWidth,0),w.ListTools).X;
            foreach(var action in actions.Where(a=>a.IsVisible))
            {
                var start=action.TranslatePoint(new Point(),w.ListTools).X;
                Need(start>=edge-1,$"overlapping filter or actions at width {width}, {action.Name}, {edge}/{start}");
                edge=start+action.ActualWidth;
            }
            foreach(var control in new FrameworkElement[]{w.Listing,w.CopyButton,w.AttachButton,w.MountOptions,w.FolderButton,
                w.TypeFilter,w.Address,w.VersionButton,w.ReviewButton,w.LocalButton,w.Search})
            {
                var point=control.TranslatePoint(new Point(),w.LayoutRoot);
                Need(control.IsVisible && point.X>=-1 && point.Y>=-1 && control.ActualWidth>=24 &&
                    point.X+control.ActualWidth<=w.LayoutRoot.ActualWidth+1 &&
                    point.Y+control.ActualHeight<=w.LayoutRoot.ActualHeight+1,
                    $"browser {width} layout for {control.Name} at {point}, width {control.ActualWidth}");
            }
        }
        Need(AutomationProperties.GetName(w.FolderButton)=="Open as folder" &&
            (string)w.FolderButton.Content=="As folder","the narrow folder button keeps a descriptive name");
        await ReviewFolderChoice(true);
        await EnglishHelp();
        w.BrowseScope.SelectedIndex=1;
        w.Search.Text=first.Entry.Name;
        await w.PendingListing;
        Need(w.Listing.Items.Cast<FileRow>().Any(item=>item.Entry==first.Entry) &&
            w.ListingTitle.Text=="Search volume","name search uses the catalog, not translated labels");
        Need(scans==0 && !w.WatchingDevices && w.Reader?.Mount==null,"no discovery or mount");
        w.Close();
        await Until(()=>!w.IsVisible,"English browser closed");
        Console.WriteLine("PASS  English browser, synthetic device, demo, selection, volume search and five layouts");
    }
}

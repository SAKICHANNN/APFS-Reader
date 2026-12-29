using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using System.IO;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Two normal WPF windows in this test process only. The synthetic
    // inventory never enumerates devices or creates a mount.
    static async Task DesktopNavigation()
    {
        Need(DesktopWindows.Handles([]) && DesktopWindows.Handles(["--drives"]) &&
            DesktopWindows.Handles(["--browse"]),"startup routes");
        foreach(string[] args in new string[][]{["--self-test"],["--demo"],["--index","p"],["--image","p"],["p.apfs"],
            ["--drives","p"],["--browse","p"],["--unknown"]})
            Need(!DesktopWindows.Handles(args),"preserve specific and invalid argument handling");

        static T Hidden<T>(T win) where T:Window
        {
            win.ShowActivated=win.ShowInTaskbar=false;
            win.Opacity=0;
            win.WindowStartupLocation=WindowStartupLocation.Manual;
            win.Left=win.Top=-32000;
            return win;
        }
        var centers=new List<DriveCenter>();
        var viewers=new List<MainWindow>();
        TaskCompletionSource<IReadOnlyList<DriveStatus>>? stall=null;
        int polls=0;
        IReadOnlyList<char> letters=['T','Z'];
        DriveCenter Manager()
        {
            var win=Hidden(new DriveCenter(list:token=>
            {
                polls++;
                return stall?.Task.WaitAsync(token)??Task.FromResult<IReadOnlyList<DriveStatus>>([]);
            },letters:()=>letters));
            centers.Add(win);
            return win;
        }
        MainWindow Browser()
        {
            var win=Hidden(new MainWindow());
            viewers.Add(win);
            return win;
        }
        async Task Ready(DriveCenter center)
        {
            await Until(()=>center.IsVisible && center.Actions.IsEnabled && center.Empty.IsVisible &&
                center.ExploreFiles.IsVisible && center.ExploreFiles.IsEnabled,"standalone drive list");
            Need(center.Owner==null && center.ExploreFiles.Focusable &&
                AutomationProperties.GetAutomationId(center.ExploreFiles)=="ExploreFiles","browser entry available");
        }
        await HomeChecks();
        await HomeVolumeChecks();
        await ReopenManager();
        await OtherManagerConnections();
        var windows=new DesktopWindows(app,Manager,Browser);
        windows.Start([]);
        var c=centers.Single();
        await Ready(c);
        Need(c.Everyday && c.FindDisks.IsVisible && !c.ToolsPanel.IsVisible && app.MainWindow==c && viewers.Count==0 && polls==1 && c.Sources.Items.Count==1 &&
            c.Sources.SelectedItem is DriveChoice {Request.Demo:true},"drive first, no automatic device selection");
        await CenterSnap(c,"start-drives");
        c.Width=710;c.Height=490;
        await CenterSnap(c,"start-drives-small");
        Need(c.ExploreFiles.ActualWidth>60 && c.Notice.ActualWidth>220,"compact entry and status");
        Click(c.ExploreFiles);
        var view=viewers.Single();
        await Until(()=>view.IsVisible && view.DrivesButton.IsEnabled,"browser visible");
        Need(view.Owner==null && view.DeviceBadge.Text=="离线启动" && view.Devices.Children.Count==0 &&
            view.Reader==null,"browse without device inspection");
        await CenterSnap(view,"start-files");
        Click(c.ExploreFiles);
        Click(view.DrivesButton);
        Need(viewers.Count==1 && centers.Count==1 && polls==1,"no nested manager or duplicate browser");

        string signature=new('A',64);
        c.RememberDevice(new("测试","回执.apfswork",Guid.NewGuid(),20,signature));
        var fromBrowser=new DriveChoice("审阅卷","需确认",new(){Demo=true,Checkpoint=16},"须核对",true);
        c.LocalChanges.IsChecked=true;
        c.SelectLog(Path.Combine(Root,"scratch","untouched.apfswork"),true);
        var selected=c.Sources.SelectedItem;
        windows.OpenManager(fromBrowser,'Z',true);
        Need(ReferenceEquals(c.Sources.SelectedItem,selected) && c.LocalChanges.IsChecked==true && c.LogName.Text.Contains("untouched") &&
            c.SavedDigest.Text==signature && view.ToastText.Text.Contains("工作区"),"preserve unfinished selection and receipts");
        c.LocalChanges.IsChecked=false;
        windows.OpenManager(fromBrowser,'Z',true);
        Need(ReferenceEquals(c.Sources.SelectedItem,fromBrowser) && (string)c.Letters.SelectedItem=="Z:" && c.Streams.IsChecked==true &&
            !c.Connect.IsEnabled && c.AllowRisk.IsChecked!=true && c.SavedDigest.Text==signature,"explicit handoff without consent");
        c.AllowRisk.IsChecked=true;
        windows.OpenManager(fromBrowser,'U',false);
        Need(c.Sources.Items.Count==2 && c.AllowRisk.IsChecked==false && c.Streams.IsChecked==false &&
            c.Letters.SelectedIndex<0 && !c.Connect.IsEnabled,"repeat resets consent and never substitutes a letter");
        await c.Reload();
        Need(c.Letters.SelectedIndex<0 && c.SavedDigest.Text==signature && c.LetterHint.IsVisible &&
            c.LetterHint.Text.Contains("U:"),"refresh keeps missing letter and receipt");
        await CenterSnap(c,"unavailable-letter");
        c.AllowRisk.IsChecked=true;
        Need(!c.Connect.IsEnabled && !c.CreateNative.IsEnabled,"missing requested letter is not ready");
        c.Letters.SelectedItem="T:";
        Need(c.Connect.IsEnabled && c.CreateNative.IsEnabled && !c.LetterHint.IsVisible,
            "manual letter selection restores actions immediately");
        c.AllowRisk.IsChecked=false;
        stall=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait=c.Reload();
        var next=new DriveChoice("新的选择","说明",new(){Demo=true});
        windows.OpenManager(next,'T',false);
        Need(!c.ExploreFiles.IsEnabled && ReferenceEquals(c.Sources.SelectedItem,fromBrowser),"busy manager preserves source");
        await Until(()=>c.Elapsed.IsVisible && c.Elapsed.Text.Contains(':'),"live elapsed time during delayed inventory");
        Need(c.Notice.Text.Contains("正在核实") && c.Cancel.IsVisible && c.Busy.IsVisible &&
            c.Elapsed.ActualWidth>=c.Elapsed.DesiredSize.Width-1,"clock preserves status and cancel");
        await CenterSnap(c,"start-drives-busy");
        stall.SetResult([]);stall=null;
        await wait;
        Need(ReferenceEquals(c.Sources.SelectedItem,fromBrowser) && c.ExploreFiles.IsEnabled,"no queued handoff after refresh");

        Need(!c.Elapsed.IsVisible && c.Elapsed.Text=="" && !c.Busy.IsVisible,"success clears elapsed time");
        stall=new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled=c.Reload();
        await Until(()=>c.Elapsed.IsVisible,"elapsed time reset for second request");
        Click(c.Cancel);
        await cancelled;
        stall=null;
        Need(!c.Elapsed.IsVisible && c.Elapsed.Text=="" && !c.Busy.IsVisible && c.Notice.Text.Contains("已取消") &&
            c.ExploreFiles.IsEnabled,"cancel clears timer without losing notice");
        c.Close();
        await Until(()=>!c.IsVisible && view.IsVisible && app.MainWindow==view,"closing manager leaves browser");
        Click(view.DrivesButton);
        var again=centers[1];
        await Ready(again);
        Need(again.SavedDigest.Text=="" && centers.Count==2,"new manager has no receipt from closed window");
        view.Close();
        await Until(()=>!view.IsVisible && again.IsVisible && app.MainWindow==again,"closing browser leaves manager");
        again.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        windows.Start(["--browse"]);
        var direct=viewers[1];
        Need(direct.IsVisible && centers.Count==2 && direct.DeviceBadge.Text=="离线启动","explicit browse, no drive list");
        direct.Close();
        await Until(()=>!direct.IsVisible,"browser closed");
        windows.Start(["--drives"]);
        var advanced=centers[2];
        await Ready(advanced);
        Need(!advanced.Everyday && advanced.ToolsPanel.IsVisible && advanced.ChangeView.Content as string=="返回首页" &&
            advanced.Title=="Windows 盘符管理  ·  APFS Reader","direct advanced launch offers a way home");
        advanced.Width=710;
        advanced.Height=490;
        await CenterSnap(advanced,"start-advanced-small");
        Click(advanced.ChangeView);
        Need(advanced.Everyday && advanced.ChangeView.Content as string=="高级工具" &&
            advanced.Title=="APFS Reader  ·  我的硬盘","advanced launch can return home");
        advanced.Close();
        foreach(string lang in new[]{"en","zh"})
        {
            UiLanguage.Start(["--lang",lang],System.Globalization.CultureInfo.CurrentUICulture);
            int forbidden=0,created=0;
            Exception Unexpected()
            {
                Interlocked.Increment(ref forbidden);
                return new InvalidOperationException("A preview cannot use a device, mount or Explorer.");
            }
            var blocked=new DriveHomeOperations(_=>throw Unexpected(),(_,_,_,_)=>throw Unexpected(),
                (_,_)=>throw Unexpected(),_=>throw Unexpected());
            var home=Hidden(new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),
                letters:()=>[]){HomeOps=blocked});
            MainWindow? sample=null;
            var examples=new DesktopWindows(app,()=>home,()=>
            {
                created++;
                return sample=Hidden(new MainWindow{InspectDevices=_=>throw Unexpected()});
            });
            examples.Start([]);
            await Ready(home);
            Need(home.PreviewSample.IsVisible && home.PreviewSample.IsEnabled && home.PreviewSample.Focusable &&
                home.OpenSample.Content as string==DriveText.TryDemo && home.PreviewSample.Content as string==DriveText.PreviewSample &&
                AutomationProperties.GetHelpText(home.PreviewSample)==DriveText.PreviewHint &&
                AutomationProperties.GetHelpText(home.OpenSample)==DriveText.DemoHint && created==0,
                "two distinct accessible demo options with no free letters");
            home.Width=710;
            home.Height=490;
            await CenterSnap(home,"demo-"+lang+"-small");
            Need(home.Scroll.ScrollableWidth==0 && home.OpenSample.ActualWidth>40 && home.PreviewSample.ActualWidth>40,
                "two visible sample options at compact width");
            home.RecoveryContrast(true);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(home.PreviewSample.Style==home.FindDisks.Style,"high contrast preview");
            home.RecoveryContrast(false);
            Click(home.PreviewSample);
            await Until(()=>sample?.Current!=null && home.PreviewSample.IsEnabled,"read the actual built-in sample");
            var seen=sample!;
            await seen.PendingListing;
            Need(seen.Reader is {Device:null,Mount:null} && seen.Reader.Location==Session.DemoPath &&
                !seen.WatchingDevices && seen.BrowserPage.IsVisible && seen.Current!.Root.Children.Count>0 &&
                home.Cards.Items.Count==0 && forbidden==0,"preview has files without a volume attachment");
            var same=seen.Reader;
            await home.TryPreviewSample();
            Need(ReferenceEquals(same,seen.Reader) && created==1 && forbidden==0,"reuse one viewer and one session");
            var hold=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending=seen.ChangeSource(()=>hold.Task);
            try
            {
                await home.TryPreviewSample();
                Need(home.Notice.Text==DriveText.PreviewBusy && created==1 && forbidden==0,
                    "no replacement during a source transition");
            }
            finally{hold.SetResult();}
            await pending;
            Need(ReferenceEquals(same,seen.Reader) && forbidden==0,"no queued retry");
            home.Close();
            await Until(()=>!home.IsVisible && seen.IsVisible && app.MainWindow==seen,"independent sample lifetime");
            seen.Close();
            await Until(()=>!seen.IsVisible,"close sample");
            Need(forbidden==0,"unused sample drive actions");
        }
        Console.WriteLine("PASS  offline demo preview with no free letters, both languages and no device or mount calls");
        await LocalFileStartup();
        Need(app.Windows.Count==0,"all navigation windows closed");
        Console.WriteLine("PASS  drive-first startup, offline browser, one manager, receipts, pending work and both close orders");
    }
}

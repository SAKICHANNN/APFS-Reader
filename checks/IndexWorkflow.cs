using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Export;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static string IndexFolder()=>Directory.CreateDirectory(Path.Combine(Root,"index-ui",Guid.NewGuid().ToString("N"))).FullName;
    static SavedIndex DetachedIndex(string dir,bool historical)
    {
        string name=historical?"DemoTimeline":"Gaps";
        using var s=Session.Image(Path.Combine(Root,"sample",name+".apfs"));
        var v=s.Inspect(s.Layout.Single(),historical?16UL:null);
        s.Read(v.Selection.Volumes.Single());
        return s.SaveIndex(dir);
    }
    static async Task IndexStartup()
    {
        var ui=w.Offline;
        string dir=IndexFolder();
        var old=DetachedIndex(dir,true);
        var partial=DetachedIndex(dir,false);
        Need(old.Origin.Historical && partial.Origin.Partial,"metadata from independent sessions");
        await w.InitializeAsync(["--index",old.Path]);
        Need(ui.IsVisible && ui.Current?.Origin==old.Origin && w.Reader==null &&
            w.EmptyDevices.Text=="尚未检测设备" && ui.NoticeText.Text.Contains("历史"),"offline launch defers device discovery");
        await Snap("index-history");
        await w.OpenIndexAsync(partial.Path);
        Need(ui.Current?.Origin==partial.Origin && ui.NoticeText.Text.Contains("不完整") && ui.NoticeText.Text.Contains("分支"),"partial state");
        ui.Filter.SelectedIndex=9;
        await ui.Pending;
        Need(ui.Items.Items.Count==1 && ((IndexPanel.Line)ui.Items.Items[0]).Row.MissingBranches>0,"visible gaps filter");
        await Snap("index-gaps");
        await Smallest("index-gaps",ui.BackButton,ui.Heading,ui.Notice,ui.Address,ui.Query,ui.Items,ui.InfoButton,ui.ChangeButton,ui.Footer);
        InputKey(ui.Query,Key.Escape);
        await ui.Pending;
        Need(ui.IsVisible && ui.Filter.SelectedIndex==0,"first escape clears filters");
        InputKey(ui.Query,Key.Escape);
        Need(ui.Current==null && !ui.IsVisible && w.Reader==null && w.Workspace.IsEnabled,"second escape closes offline");
        await w.InitializeAsync([old.Path]);
        Need(ui.Current?.Origin==old.Origin && !ui.Current.Pinned,"positional launch");
        ui.Query.Text="待撤销";
        var previous=ui.Pending;
        Click(ui.BackButton);
        await previous;
        Need(ui.Current==null && ui.Items.Items.Count==0 && ui.Query.Text=="" && ui.Summary.Text=="" && ui.Address.Text=="",
            "close discards stale pending search and listing");
        Console.WriteLine("PASS  independent startup, detached history, partial directory, cancellation, no active source");
        await IndexIdentity(dir);
        await OfflineNameChecks();
    }
    static async Task IndexIdentity(string dir)
    {
        SavedIndex saved;
        using(var session=Session.Image(Path.Combine(Root,"sample","IdentityWarnings.apfs")))
        {
            session.Read(session.Inspect(session.Layout.Single()).Selection.Volumes.Single());
            saved=session.SaveIndex(dir);
        }
        await w.OpenIndexAsync(saved.Path,saved.Sha256);
        var ui=w.Offline;
        ui.Filter.SelectedIndex=7;
        await ui.Pending;
        var rows=ui.Items.Items.OfType<IndexPanel.Line>().ToArray();
        Need(w.Reader==null && ui.Current?.Origin.Version==2 && rows.Length==4 &&
            rows.Count(r=>r.State=="路径冲突" && !r.Row.WithLayout)==2 &&
            rows.Count(r=>r.State=="名称待核对" && r.Row.WithLayout && r.Row.Problem==null)==2,"offline identity issue states");
        var warning=rows.Single(r=>r.Row.Name=="待核对.txt");
        ui.Items.SelectedItem=warning;
        await Snap("index-identity");
        Need(Rendered<TextBlock>(ui.Items).Any(t=>t.Text=="名称待核对"),"offline warning rendered");
        Click(ui.DetailsButton);await Dialog("离线记录详情");
        var details=Rendered<TextBox>(w.ModalContent).Select(t=>t.Text).ToArray();
        Need(details.Contains(DirectoryIndex.Label(warning.Row.IdentityNotice!)) &&
            details.Contains("当时可读取，未核对正文"),"offline notice and recorded layout both visible");
        await Snap("index-identity-details");
        Action("关闭");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(ui.BackButton);
        Console.WriteLine("PASS  offline identity warnings, conflict labels and readable layout in details");
    }
    static async Task IndexWorkflow()
    {
        var s=w.Reader!;
        var ui=w.Offline;
        var liveListing=w.Listing.ItemsSource;
        string dir=IndexFolder();
        Click(w.VolumeInfoButton);await Dialog("卷详情");
        var pane=(VolumePanel)w.ModalWorkspace.Content;
        var save=pane.Overview.Children.OfType<Button>().Single(x=>x.Content?.ToString()=="保存离线目录…");
        await Snap("index-menu");
        Click(save);await Dialog("保存离线目录");await Snap("index-save");Action("取消");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(!w.Veil.IsVisible && !ui.IsVisible && w.Reader==s,"cancel leaves live view active");
        var export=w.SaveIndexTo(s,dir);
        await Dialog("离线目录已保存");Action("查看离线目录");
        await export;await ui.Pending;
        string file=Directory.EnumerateFiles(dir,"*.apfsindex").Single();
        var index=ui.Current!;
        Need(ui.IsVisible && index.Pinned && index.Totals.Entries==15 &&
            !w.Workspace.IsEnabled && !w.SideRail.IsEnabled && ui.Items.Items.Count==4,"save and reopen after hash comparison");
        await Snap("index-root");
        var rootRows=ui.Items.Items.OfType<IndexPanel.Line>().ToList();
        ui.Items.SelectedItem=rootRows.Single(x=>x.Row.Name=="旅行手记");
        InputKey(ui.Items,Key.Enter);await ui.Pending;
        Need(ui.Folder?.Name=="旅行手记" && ui.UpButton.IsEnabled && ui.Address.Text==@"\旅行手记","enter folder");
        InputKey(ui.Items,Key.Back);await ui.Pending;
        Need(ui.Folder==index.Root && ui.Selected?.Name=="旅行手记","parent selection restored");
        ui.Address.Text="旅行手记/行程表.csv";
        InputKey(ui.Address,Key.Enter);await ui.Pending;
        Need(ui.Selected?.Length==89 && ui.Selected.Name=="行程表.csv","exact nested path");
        var previous=ui.Selected;
        ui.Address.Text=@"C:\Windows\";
        InputKey(ui.Address,Key.Enter);await ui.Pending;
        Need(ui.Selected==previous && ui.Folder?.Name=="旅行手记" && w.ToastText.Text.Contains("未找到"),"no Windows path resolution");
        Click(ui.RootButton);await ui.Pending;
        ui.Query.Text="行程";
        InputKey(ui.Query,Key.Enter);await ui.Pending;
        Need(ui.Items.Items.Count==1 && ((IndexPanel.Line)ui.Items.Items[0]).Row==previous,"global name search");
        ui.Items.SelectedIndex=0;
        InputKey(ui.Items,Key.Enter);await Dialog("离线记录详情");await Snap("index-details");
        await Smallest("index-details",w.ModalButtons,w.DialogViewport);
        Action("在目录中定位");await Until(()=>ui.Folder?.Name=="旅行手记","detail locate");await ui.Pending;
        Need(ui.Query.Text=="" && ui.Selected==previous,"selection after locate");
        Click(ui.RootButton);await ui.Pending;
        ui.Filter.SelectedIndex=1;await ui.Pending;
        Need(ui.Empty.IsVisible && ui.Items.Items.Count==0 && !ui.CopyButton.IsEnabled,"no image in demo");
        ui.Filter.SelectedIndex=4;await ui.Pending;
        Need(ui.Items.Items.Count==9,"recursive document filter");
        Click(ui.SizeSort);await ui.Pending;
        var sizes=ui.Items.Items.OfType<IndexPanel.Line>().Select(x=>x.Row.Length!.Value).ToList();
        Need(sizes.SequenceEqual(sizes.OrderDescending()),"sort by recorded size");
        ui.Items.SelectedIndex=2;
        await Snap("index-find");
        await Smallest("index-find",ui.Items,ui.Query,ui.Filter,ui.Heading,ui.Address,ui.SizeSort,ui.DateSort,ui.ChangeButton,ui.CopyButton,ui.DetailsButton);
        Click(ui.DateSort);await ui.Pending;
        ui.Query.Text="旧查询";var task=ui.Pending;
        ui.Query.Text="旅行手记/行程";await ui.Pending;await task;
        Need(ui.Items.Items.Count==1 && ui.Count.Text.Contains("子目录"),"late query cannot replace selected results");
        Click(ui.ResetQuery);await ui.Pending;
        Need(ui.Items.Items.Count==9,"clear query preserves filter");
        foreach(var (hash,title) in new[]{(index.Sha256.ToUpperInvariant(),"目录摘要一致"),(new string('0',64),"目录摘要不一致"),("bad","摘要格式有误")})
        {
            Click(ui.InfoButton);await Dialog("来源与摘要");
            if(title=="目录摘要一致")await Snap("index-origin");
            Action("核对摘要…");await Dialog("核对目录摘要");
            var input=w.ModalContent.Children.OfType<Border>().Select(x=>x.Child).OfType<TextBox>().Single();
            input.Text=hash;Action("核对");await Dialog(title);Action("关闭");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        var invalid=w.OpenIndexAsync(file,new string('0',64));
        await Dialog("操作没有完成");Action("关闭");await invalid;
        Need(ui.Current==index && ui.Items.Items.Count==9 && ui.IsVisible,"failed new import retains existing page");
        await w.OpenImageAsync(Path.Combine(Root,"sample","Gaps.apfs"));
        Need(w.Reader==s && s.Catalog?.Stats.ReadableFiles==11 && s.Mount==null,"offline cannot switch live session");
        Click(ui.BackButton);
        Need(!ui.IsVisible && ui.Current==null && w.Listing.ItemsSource==liveListing && w.BrowserPage.IsVisible &&
            w.Workspace.IsEnabled && w.SideRail.IsEnabled && !w.Veil.IsVisible,"return without disturbing active live catalog");
        Console.WriteLine("PASS  offline WPF, pinned export, drilldown, sort, filter, address, digest and live isolation");
    }
    static async Task IndexLarge()
    {
        string dir=IndexFolder();
        var saved=await Task.Run(()=>
        {
            using var s=Session.Image(Path.Combine(Root,"sample","Crowded.apfs"));
            var v=s.Inspect(s.Layout.Single());
            s.Read(v.Selection.Volumes.Single());
            return s.SaveIndex(dir);
        });
        var ui=w.Offline;
        var timer=Stopwatch.StartNew();
        long previous=0,max=0;
        void CheckTime()
        {
            long t=timer.ElapsedMilliseconds;
            max=Math.Max(t-previous,max);previous=t;
        }
        var tick=new DispatcherTimer(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(16)};
        tick.Tick+=(_,_)=>CheckTime();tick.Start();
        try
        {
            await w.OpenIndexAsync(saved.Path,saved.Sha256);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CheckTime();
            long opened=previous;
            Need(ui.Current?.Totals.Images==100000 && ui.Items.Items.Count==100000 && w.Reader==null,"100k detached listing");
            Need(ui.Items.ItemContainerGenerator.ContainerFromIndex(0)!=null &&
                ui.Items.ItemContainerGenerator.ContainerFromIndex(99_999)==null,"100k virtualized listing");
            Click(ui.NameSort);await ui.Pending;
            Need(((IndexPanel.Line)ui.Items.Items[0]).Name.StartsWith("相片 099999",StringComparison.Ordinal),"reverse offline folder");
            ui.Filter.SelectedIndex=1;
            var initial=ui.Pending;
            for(int n=0;n<20;n++)ui.Query.Text=$"相片 {n:000000}";
            ui.Query.Text=".dng";
            await ui.Pending;await initial;
            Need(ui.Items.Items.Count==25000 && ((IndexPanel.Line)ui.Items.Items[0]).Name.Contains("099996"),"rapid switch and indexed search");
            ui.Items.SelectedIndex=24999;
            ui.Items.ScrollIntoView(ui.Items.SelectedItem);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            CheckTime();
            Need(ui.Items.ItemContainerGenerator.ContainerFromIndex(24999)!=null &&
                ui.Items.ItemContainerGenerator.ContainerFromIndex(0)==null &&
                ui.Selected!.Name.Contains("000000"),"far end after recycle");
            Console.WriteLine($"PASS  100k offline, open {opened} ms, reverse + 21 searches + 25k RAW end {previous-opened} ms, max dispatcher {max} ms");
        }
        finally{tick.Stop();}
        await Snap("index-raw");
        Click(ui.BackButton);
        Need(!ui.IsVisible && ui.Current==null && ui.Items.Items.Count==0,"100k cleared");
    }
}

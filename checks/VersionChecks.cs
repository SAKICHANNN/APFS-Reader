using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Core;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task CompareToFirst()
    {
        Need(w.DiffButton.IsVisible && w.DiffButton.IsEnabled,"version comparison available");
        Click(w.DiffButton);
        await Dialog("选择对照版");
        Action("继续");
        await Until(()=>w.Differences.IsVisible && !w.Veil.IsVisible,"diff view",30000);
        await w.Differences.PendingFilter;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        w.UpdateLayout();
    }
    static async Task Timeline(bool reports)
    {
        var panel=w.Differences;
        var original=w.Current!;
        await CompareToFirst();
        Need(!w.Workspace.IsEnabled && !w.SideRail.IsEnabled && panel.Entries.Items.Count==17 &&
            panel.Current is {CheckedFiles:0,Reference.VolumeXid:16,Current.VolumeXid:20},"timeline initial state");
        await Snap("versions");
        Click(panel.InfoButton);await Dialog("对照说明");Action("关闭");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        ((RadioButton)panel.Scopes.Children[3]).IsChecked=true;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==2,"clickable changed field scope");
        panel.Entries.SelectedItem=panel.Entries.Items.Cast<VersionPanel.Line>().Single(l=>l.Item.Reference?.ObjectId==42);
        Click(panel.HashButton);await Dialog("复核两个版本的正文");Action("取消");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(panel.Current!.CheckedFiles==0,"no hashes before confirmed");
        Click(panel.HashButton);await Dialog("复核两个版本的正文");Action("开始复核");
        await Dialog("两个版本的正文相同");await panel.PendingFilter;
        Need(panel.Current.CheckedFiles==1 && panel.Current.DifferentFiles==0 && panel.Selected?.Reference?.ObjectId==42,
            "selection after rereads");
        Action("返回对照");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        panel.Entries.SelectedItem=panel.Entries.Items.Cast<VersionPanel.Line>().Single(l=>l.Item.Reference?.ObjectId==41);
        Click(panel.HashButton);await Dialog("复核两个版本的正文");Action("开始复核");
        await Dialog("两个版本的正文不同");await panel.PendingFilter;
        await Snap("versions-sha");
        Action("返回对照");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(panel.Current.CheckedFiles==2 && panel.Current.DifferentFiles==1,"separate body checks");
        await Snap("versions-changed");
        await Smallest("versions",panel.Metrics,panel.QueryBox,panel.Entries,panel.HashButton,panel.DetailsButton,
            panel.BackButton,panel.ChangeButton,panel.SaveButton,panel.Filter,panel.PairButton);
        await PairDialogs(reports);
        panel.Filter.SelectedIndex=8;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==1,"body mismatch filter");
        Click(panel.SaveButton);await Dialog("导出版本对照");Action("取消");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if(reports)
        {
            var dir=Path.Combine(Root,"review-check");
            Directory.CreateDirectory(dir);
            var save=w.SaveVersionReport(panel.Current,dir);
            await Dialog("报告已保存并回读",30000);Action("关闭");
            var receipt=await save;
            Need(receipt.Items==17 && File.ReadAllLines(receipt.Path).Length==19 && panel.Entries.Items.Count==1,
                "report includes all rows, filter unchanged");
        }
        panel.Entries.SelectedIndex=0;
        InputKey(panel.Entries,Key.Enter);
        await Dialog("字段有变化");await Snap("versions-details");Action("定位当前项");
        await Until(()=>!panel.IsVisible && w.Listing.SelectedItem is FileRow {Entry.ObjectId:41},"locate current");
        Need(original==w.Current && w.Workspace.IsEnabled,"locating preserved current tree");
        Click(w.DiffButton);
        Need(panel.IsVisible && panel.Current.CheckedFiles==2,"restore earlier diff");
        panel.Filter.SelectedIndex=0;
        ((RadioButton)panel.Scopes.Children[1]).IsChecked=true;await panel.PendingFilter;
        panel.Entries.SelectedItem=panel.Entries.Items.Cast<VersionPanel.Line>().Single(l=>l.Item.Reference?.ObjectId==111);
        Need(!panel.HashButton.IsEnabled,"single-sided row cannot be compared");
        Click(panel.DetailsButton);await Dialog("仅对照版列出");Action("打开对照版…");
        await Dialog("切换到对照版");Action("取消");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(panel.IsVisible && original==w.Current,"cancel leaves active version unchanged");
        Click(panel.DetailsButton);await Dialog("仅对照版列出");Action("打开对照版…");
        await Dialog("切换到对照版");Action("打开对照版");
        await Until(()=>!panel.IsVisible && w.Listing.SelectedItem is FileRow {Entry.ObjectId:111},"intentional switch");
        Need(w.Current?.Historical==true && panel.Current==null && w.Reader?.Active?.Selection.Checkpoint.Xid==16,
            "activated exact version");
        await Snap("versions-located");
        await w.OpenImageAsync(Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));await w.PendingListing;
        Console.WriteLine("PASS  version UI, filters, separate rereads, cancel, report selection and exact navigation");
    }
    static async Task GuardedHistory()
    {
        await w.OpenImageAsync(Path.Combine(Root,"sample","CrossedIndex.apfs"));await w.PendingListing;
        await CompareToFirst();
        var panel=w.Differences;
        Need(panel.Current?.Reference.Protection?.BlockedFiles==1 && panel.StateTitle.Text.Contains("区段冲突"),
            "overlap visible on comparison");
        panel.Filter.SelectedIndex=4;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==1,"isolated cross-version conflict filter");
        panel.Entries.SelectedIndex=0;
        Need(!panel.HashButton.IsEnabled && panel.Selected?.Reference?.Allocation==AllocationCheck.IndexOverlap &&
            ((VersionPanel.Line)panel.Entries.Items[0]).Reference=="已拦截","explicit blocked status");
        await Snap("versions-guard");
        Click(panel.DetailsButton);await Dialog("字段有变化");Action("打开对照版…");
        await Dialog("切换到对照版");Action("打开对照版");
        await Until(()=>!panel.IsVisible && w.Listing.SelectedItem is FileRow {Entry.ObjectId:41},"locate blocked older entry");
        Need(!w.CopyButton.IsEnabled && w.AlertText.Text.Contains("跨版本区段重叠"),"do not offer blocked copy");
        w.BrowseScope.SelectedIndex=1;
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.Conflicts;await w.PendingListing;
        Need(w.Listing.Items.Count==1 && ((FileRow)w.Listing.Items[0]).State=="跨版本区段冲突","filter by known conflict");
        await Snap("versions-blocked");
        Console.WriteLine("PASS  cross-version protected UI, blocked reads, correct selection and persistent guard");
    }
    static async Task DiffSnapshots()
    {
        var v=w.Current!;
        Click(w.DiffButton);await Dialog("选择对照版");Action("继续");
        await Dialog("选择对照快照");
        var filter=w.ModalContent.Children.OfType<Border>().Select(x=>x.Child).OfType<TextBox>().Single();
        var menu=w.ModalContent.Children.OfType<ComboBox>().Single();
        filter.Text="snapshot 317";
        Need(!menu.IsEnabled && menu.Items.Count==0,"exclude active snapshot");
        filter.Text="snapshot 511";Need(menu.Items.Count==1,"unique snapshot choice");
        Action("对照目录");
        var panel=w.Differences;
        await Until(()=>panel.IsVisible && !w.Veil.IsVisible,"compare snapshots");
        panel.Query.Text="file";await panel.PendingFilter;
        Need(v==w.Current && panel.Current?.Reference.SnapshotName=="Snapshot 511" &&
            panel.Current.Current.SnapshotName=="Snapshot 317","two named versions");
        panel.Entries.SelectedItem=panel.Entries.Items.Cast<VersionPanel.Line>().Single(l=>l.Item.Current?.Name=="file");
        Need(panel.HashButton.IsEnabled,"file present on both snapshots");
        await Snap("versions-snapshots");
        InputKey(panel.Entries,Key.Escape);
        Need(!panel.IsVisible && w.Workspace.IsEnabled && w.SideRail.IsEnabled,"leave comparison by Escape");
    }
    static async Task LargeDiff()
    {
        var panel=w.Differences;
        var sw=Stopwatch.StartNew();
        await CompareToFirst();
        Need(panel.Entries.Items.Count==100000 && panel.Current is {Diff.Totals.SameFields:100000},"all 100k paths");
        long initial=sw.ElapsedMilliseconds;
        int realized=Enumerable.Range(0,200).Count(i=>panel.Entries.ItemContainerGenerator.ContainerFromIndex(i)!=null);
        Need(realized is >0 and <150 && panel.Entries.ItemContainerGenerator.ContainerFromIndex(99999)==null,
            "bounded diff table");
        panel.Entries.ScrollIntoView(panel.Entries.Items[99999]);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        w.UpdateLayout();
        Need(panel.Entries.ItemContainerGenerator.ContainerFromIndex(99999)!=null,"last comparison row accessible");
        await Snap("versions-100k");
        panel.Filter.SelectedIndex=10;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==100000,"RAW and JPG in image filter");
        panel.Filter.SelectedIndex=11;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==0 && panel.Empty.IsVisible,"no implied videos");
        panel.Filter.SelectedIndex=9;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==100000,"photos and video filter");
        sw.Restart();
        panel.Query.Text=".jpg";var stale=panel.PendingFilter;
        panel.Query.Text="999";var older=panel.PendingFilter;
        panel.Query.Text="099999";var input=sw.ElapsedMilliseconds;
        await Task.WhenAll(stale,older,panel.PendingFilter);
        Need(panel.Entries.Items.Count==1 && ((VersionPanel.Line)panel.Entries.Items[0]).Item.Current?.ObjectId==2099999,
            "latest query of large comparison");
        Console.WriteLine($"PASS  100,000 version paths, {initial}ms to render, {realized} visible rows, {input}ms input, {sw.ElapsedMilliseconds}ms search");
        Click(panel.BackButton);
    }
}

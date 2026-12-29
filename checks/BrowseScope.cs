using System.Diagnostics;
using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task BrowseChecks()
    {
        w.ShowDevices([]);
        await w.OpenImageAsync(Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));await w.PendingListing;
        var c=w.Current!;
        await w.Go(c.Find("读取测试")!);
        w.Search.Text="海岸";await w.PendingListing;
        Need(w.BrowseScope.SelectedIndex==0 && w.Listing.Items.Count==0 && !w.CopyButton.IsEnabled,"no sibling match by default");
        w.BrowseScope.SelectedIndex=1;await w.PendingListing;
        Need(w.Listing.Items.Count==1 && w.ListingTitle.Text=="全卷搜索","explicit volume search");
        w.Listing.SelectedIndex=0;
        var selected=(FileRow)w.Listing.SelectedItem;
        Need(selected.Entry.Parent==c.Find("旅行手记") && w.LocateButton.IsVisible,"show result folder");
        await Snap("browse-whole");
        await Smallest("browse-whole",w.BrowseScope,w.Search,w.Address,w.TypeFilter,w.LocateButton,w.CopyButton);
        Click(w.LocateButton);await w.PendingListing;await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.BrowseScope.SelectedIndex==0 && w.Search.Text=="" && w.TypeFilter.SelectedIndex==0 &&
            w.Listing.SelectedItem is FileRow found && found.Entry==selected.Entry && w.Address.Text==selected.Folder &&
            !w.LocateButton.IsVisible,"locate exact search result");
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.Documents;await w.PendingListing;
        Need(w.Listing.Items.Count>0 && w.Listing.Items.Cast<FileRow>().All(r=>r.Folder==selected.Folder),"local type filter");
        await Snap("browse-local");
        await Smallest("browse-local",w.BrowseScope,w.Search,w.Address,w.TypeFilter,w.CopyButton);
        w.BrowseScope.SelectedIndex=1;await w.PendingListing;
        Need(w.Listing.Items.Count==9 && w.Listing.SelectedItems.Count==0,"explicit whole document filter");
        InputKey(w.Listing,Key.Escape);await w.PendingListing;
        Need(w.BrowseScope.SelectedIndex==0 && w.TypeFilter.SelectedIndex==0 && w.Address.Text==selected.Folder,"return to working folder");

        w.Listing.SelectedItem=w.Listing.Items.Cast<FileRow>().Single(x=>x.Entry==selected.Entry);
        Click(w.VersionButton);
        await Dialog("选择容器检查点");Choice(1);Action("继续");
        await Dialog("这是历史检查点");Action("浏览历史目录");
        await Until(()=>w.Current!=c && !w.Veil.IsVisible,"switch checkpoint");
        await w.PendingListing;
        var previousEntry=w.Current!.Find(selected.Entry.Path);
        Need(previousEntry!=null && previousEntry!=selected.Entry && w.Current.Historical &&
            w.Listing.SelectedItems.Count==0 && !w.CopyButton.IsEnabled,"no selection carried across checkpoints");
        await w.Go(previousEntry!.Parent!);
        Need(w.Listing.SelectedItems.Count==0 && w.Listing.Items.Cast<FileRow>().Any(r=>r.Entry==previousEntry),
            "same path in historical version remains unselected");

        var meta=Path.Combine(Root,"sample","Metadata.apfs");
        await w.OpenImageAsync(meta);await w.PendingListing;
        var original=w.Current!;
        var folder=original.Find("精选")!;
        await w.Go(folder);
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.MultipleNames;await w.PendingListing;
        Need(w.Listing.Items.Count==1,"one alias in this directory");
        w.Listing.SelectAll();
        Need(w.Reader!.Plan(w.Listing.SelectedItems.Cast<FileRow>().Select(x=>x.Entry)).Files==1,"local copy scope");
        w.BrowseScope.SelectedIndex=1;await w.PendingListing;
        Need(!w.CopyButton.IsEnabled && w.Listing.Items.Count==3,"changed scope clears selection");
        var aliases=w.Listing.Items.Cast<FileRow>().ToList();
        var first=aliases.Single(x=>x.Entry==original.Find("精选/入选.raw"));
        var focus=aliases.Single(x=>x.Entry==original.Find("原片.raw"));
        Need(first.Entry.ObjectId==focus.Entry.ObjectId,"two paths to one object");
        w.Listing.SelectedItem=first;
        w.Listing.SelectedItems.Add(focus);
        w.Listing.CurrentCell=new DataGridCellInfo(focus,w.Listing.Columns[2]);
        await w.OrderByColumn(w.Listing.Columns[0]);
        Need(w.Listing.SelectedItem==first && w.Listing.SelectedItems.Count==2 &&
            w.Listing.SelectedItems.Contains(focus) && w.Listing.CurrentCell.Item==focus &&
            w.Listing.CurrentCell.Column==w.Listing.Columns[2] && w.CopyButton.IsEnabled,"sort keeps exact selection, primary and current cell");
        await Snap("browse-sorted");
        var prior=w.OrderByColumn(w.Listing.Columns[0]);
        w.Search.Text="原片";var stale=w.PendingListing;
        w.BrowseScope.SelectedIndex=0;var local=w.PendingListing;
        w.Search.Text="入选";await Task.WhenAll(prior,stale,local,w.PendingListing);
        Need(w.Listing.Items.Count==1 && ((FileRow)w.Listing.Items[0]).Entry==first.Entry &&
            !w.CopyButton.IsEnabled && w.Listing.SelectedItems.Count==0,"latest query wins over sort and scope");
        w.Listing.SelectedIndex=0;
        var previous=w.Current;
        await w.OpenImageAsync(meta);await w.PendingListing;
        Need(previous!=w.Current && w.Listing.SelectedItems.Count==0 && !w.CopyButton.IsEnabled &&
            w.BrowseScope.SelectedIndex==0 && w.Search.Text=="","reopened volume has no stale selected entry");
        Console.WriteLine("PASS  local and volume search, type filter, exact alias identity, location and stale requests");

        await w.OpenImageAsync(Path.Combine(Root,"sample","CrowdedVersions.apfs"));await w.PendingListing;
        Need(w.Listing.Items.Count==100000,"dense browse fixture");
        var lead=(FileRow)w.Listing.Items[0];
        var current=(FileRow)w.Listing.Items[321];
        w.Listing.CurrentCell=new DataGridCellInfo(current,w.Listing.Columns[0]);
        w.Listing.SelectAll();
        Need(w.Listing.SelectedItems.Count==100000,"dense select all");
        var primary=w.Listing.SelectedItem;
        var elapsed=Stopwatch.StartNew();
        await w.OrderByColumn(w.Listing.Columns[0]);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.Listing.SelectedItems.Count==100000 && w.Listing.Items[99999]==lead &&
             w.Listing.SelectedItem==primary && w.Listing.CurrentCell.Item==current &&
             w.Listing.SelectedItems.Cast<FileRow>().ToHashSet().SetEquals(w.Listing.Items.Cast<FileRow>()) &&
             VisualRows(w.Listing)<160,"100k sorted selection and virtualization");
        Console.WriteLine($"PASS  100,000 selected rows sorted in {elapsed.Elapsed.TotalMilliseconds:F0} ms incl verification");
        await w.OrderByColumn(w.Listing.Columns[0]);
        w.Search.Text="098764";await w.PendingListing;
        Need(w.Listing.Items.Count==1 && !w.CopyButton.IsEnabled,"new query clears dense selection");
        Click(w.CloseSource);
        await Until(()=>w.Reader==null,"close browse fixture");
    }
}

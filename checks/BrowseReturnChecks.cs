using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task BrowseReturnChecks()
    {
        var grid=w.Listing;
        Task Alt(Key key)
        {
            Need(w.TryHistoryKey(key,ModifierKeys.Alt),"history key handled");
            return w.PendingListing;
        }
        async Task SelectedAt(int index,FileRow old)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(grid.SelectedItems.Count==1 && grid.SelectedIndex==index &&
                grid.SelectedItem is FileRow row && row!=old && row.Entry==old.Entry &&
                grid.CurrentCell.Item==row && w.CopyButton.IsEnabled,"restore just the located path in fresh rows");
            var visual=grid.ItemContainerGenerator.ContainerFromIndex(index) as DataGridRow;
            Need(visual is {IsVisible:true} && visual.TranslatePoint(new Point(),grid).Y<grid.ActualHeight &&
                visual.TranslatePoint(new Point(0,visual.ActualHeight),grid).Y>0,"restored path scrolled into view");
        }
        string path=Path.Combine(Root,"sample","Metadata.apfs");
        await w.OpenImageAsync(path);await w.PendingListing;
        var catalog=w.Current!;
        var target=catalog.Find("精选/入选.raw")!;
        var origin=catalog.Find("拍摄")!;
        await w.Go(origin);
        w.BrowseScope.SelectedIndex=1;
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.MultipleNames;
        w.Search.Text=".raw";await w.PendingListing;
        var folderColumn=grid.Columns[1];
        await w.OrderByColumn(folderColumn);
        var order=folderColumn.SortDirection;
        var entries=grid.Items.Cast<FileRow>().Select(row=>row.Entry).ToArray();
        int index=Array.IndexOf(entries,target);
        Need(index>=0 && entries.Length==3 && entries.All(x=>x.ObjectId==target.ObjectId) && order!=null,
            "three paths to one RAW file and a visible sort indicator");
        grid.SelectedIndex=index;
        var original=(FileRow)grid.SelectedItem;
        Click(w.LocateButton);await w.PendingListing;
        Need(w.Address.Text==target.Parent!.Path && w.Search.Text=="" && grid.SelectedItem is FileRow found &&
            found.Entry==target,"leave search for the precise directory");
        await w.OrderByColumn(grid.Columns[2]);
        await Alt(Key.Left);
        Console.WriteLine($"RETURN address={w.Address.Text} expected={origin.Path} text={w.Search.Text} scope={w.BrowseScope.SelectedIndex} type={w.TypeFilter.SelectedIndex} expected={(int)TypeFilterKind.MultipleNames} sort={folderColumn.SortDirection?.ToString()??"none"} expected={order?.ToString()??"none"} next={grid.Columns[2].SortDirection?.ToString()??"none"} same={grid.Items.Cast<FileRow>().Select(r=>r.Entry).SequenceEqual(entries)}");
        Need(w.Address.Text==origin.Path && w.Search.Text==".raw" && w.BrowseScope.SelectedIndex==1 &&
            w.TypeFilter.SelectedIndex==(int)TypeFilterKind.MultipleNames && folderColumn.SortDirection==order &&
            grid.Columns[2].SortDirection==null && grid.Items.Cast<FileRow>().Select(r=>r.Entry).SequenceEqual(entries),
            "restore search root, scope, filter, text, column and order");
        await SelectedAt(index,original);
        var restored=w.PendingListing;
        await Alt(Key.Right);
        Need(!w.NextButton.IsEnabled && w.PendingListing==restored && w.Search.Text==".raw" &&
            grid.SelectedIndex==index,"disabled Forward also blocks Alt+Right during search");
        InputKey(grid,Key.Escape);await w.PendingListing;
        Need(w.NextButton.IsEnabled && grid.SelectedItems.Count==0 && w.Search.Text=="","Escape clears the restored search");
        await Alt(Key.Right);
        Need(w.Address.Text==target.Parent.Path && grid.SelectedItems.Count==0,"ordinary Forward remains available after clearing");
        await Alt(Key.Left);
        Need(w.Address.Text==origin.Path && w.Search.Text=="","ordinary Back remains a directory move");
        await Alt(Key.Left);
        Need(w.Address.Text==@"\" && w.Search.Text=="" && !w.PrevButton.IsEnabled,"older directory history preserved");
        await w.OrderByColumn(grid.Columns[0]);

        // The details dialog's location action must also work in this very
        // folder. Its separate hard-link path picker has its own workflow.
        w.Search.Text=".raw";await w.PendingListing;
        grid.SelectedIndex=0;
        var local=(FileRow)grid.SelectedItem;
        var details=w.Details(local.Entry);await Dialog("文件详情");
        Action("所在目录");await details;await w.PendingListing;
        Need(w.PrevButton.IsEnabled && w.Search.Text=="" && w.Address.Text==@"\","same-folder details location");
        Click(w.PrevButton);await w.PendingListing;
        Need(w.Search.Text==".raw" && w.BrowseScope.SelectedIndex==0 && !w.NextButton.IsEnabled,
            "no duplicate forward directory for a local search");
        await SelectedAt(0,local);
        Click(w.LocateButton);await w.PendingListing;
        await w.OpenImageAsync(path);await w.PendingListing;
        Need(w.Current!=catalog && !w.PrevButton.IsEnabled && !w.NextButton.IsEnabled &&
            grid.SelectedItems.Count==0 && w.Search.Text=="","reopening even the same source drops saved search identities");

        await w.OpenImageAsync(Path.Combine(Root,"sample","CrowdedVersions.apfs"));await w.PendingListing;
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.Images;
        w.Search.Text=".dng";await w.PendingListing;
        Need(grid.Items.Count==25000,"local RAW search in 100k paths");
        const int far=24000;
        grid.SelectedIndex=far;
        var hit=(FileRow)grid.SelectedItem;
        Click(w.LocateButton);await w.PendingListing;
        Need(grid.Items.Count==100000 && grid.SelectedItem is FileRow located && located.Entry==hit.Entry,
            "locate distant row in full folder");
        grid.SelectedItems.Add(grid.Items[0]);
        Need(grid.SelectedItems.Count==2,"changed selection in unfiltered folder");
        await Alt(Key.Left);
        await SelectedAt(far,hit);
        Need(VisualRows(grid)<160,"restored search remains virtualized");
        Click(w.LocateButton);await w.PendingListing;
        var earlier=Alt(Key.Left);
        w.Search.Text="098764";
        await Task.WhenAll(earlier,w.PendingListing);
        Need(grid.Items.Count==1 && grid.Items[0] is FileRow latest && latest.Name.Contains("098764") &&
            grid.SelectedItems.Count==0 && !w.CopyButton.IsEnabled,"new input supersedes a pending restore without a stale copy selection");
        Click(w.CloseSource);await Until(()=>w.Reader==null,"release search fixture");
        Console.WriteLine("PASS  return to volume or local search, alias, sort, navigation keys, dense selection and stale restore");
    }
}

using Apfs.Desktop;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Windows.Shell;
namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task ProgressAndCancel()
    {
        var completion=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var task=w.Work("检查目录进度","准备目录",async (ct,updates)=>
        {
            await Task.Run(()=>
            {
                for(int i=1;i<=80_000;i++)updates.Report(new("构建文件列表",i,100_000));
            },ct);
            using var callback=ct.Register(()=>completion.TrySetResult(true));
            return await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
        });
        await Until(()=>w.TaskbarItemInfo.ProgressState==TaskbarItemProgressState.Normal &&
            Math.Abs(w.TaskbarItemInfo.ProgressValue-0.8)<0.00001,"latest progress and taskbar");
        Need(w.ModalContent.Children.OfType<TextBlock>().Any(x=>x.Text.Contains(80000.ToString("N0"))),
            "100k directory size is not a percentage sentinel");
        await Snap("progress");
        Action("取消");
        Need(w.TaskbarItemInfo.ProgressState==TaskbarItemProgressState.Paused,"cancel state");
        Need(await task && w.TaskbarItemInfo.ProgressState==TaskbarItemProgressState.None &&
            !w.Veil.IsVisible,"progress released");
        Console.WriteLine("PASS  80,000 progress updates coalesced, cancel and taskbar state reset");
    }
    static void InputKey(UIElement element,Key key)
    {
        var ev=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(w)!,Environment.TickCount,key)
            { RoutedEvent=Keyboard.PreviewKeyDownEvent,Source=element };
        element.RaiseEvent(ev);
        if(!ev.Handled)
        {
            ev.RoutedEvent=Keyboard.KeyDownEvent;
            element.RaiseEvent(ev);
        }
        Need(ev.Handled,"key "+key);
    }
    static int VisualRows(DependencyObject parent)
    {
        if(parent is DataGridRow)return 1;
        int n=0;
        for(int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            n+=VisualRows(VisualTreeHelper.GetChild(parent,i));
        return n;
    }
    static async Task Navigation()
    {
        w.Address.Text=@"\旅行手记\北海道";
        InputKey(w.Address,Key.Enter);await w.PendingListing;
        Need(w.Listing.Items.Count==1 && w.ListingTitle.Text=="北海道","address Enter");
        InputKey(w.Listing,Key.Back);await w.PendingListing;
        Need(w.ListingTitle.Text=="旅行手记","parent Backspace");
        Click(w.PrevButton);await w.PendingListing;
        Need(w.ListingTitle.Text=="北海道","previous view");
        Click(w.NextButton);await w.PendingListing;
        Need(w.ListingTitle.Text=="旅行手记","next view");
        w.Listing.SelectedIndex=0;
        InputKey(w.Listing,Key.Enter);await w.PendingListing;
        Need(w.ListingTitle.Text=="北海道","folder Enter");
        InputKey(w.Listing,Key.F1);await Dialog("使用帮助");
        InputKey(w,Key.Escape);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(!w.Veil.IsVisible,"dismiss help Escape");
        Console.WriteLine("PASS  routed keys, address, navigation, folder opening and close dialog");
    }
    static void Choice(int index)
    {
        var selector=w.ModalContent.Children.OfType<ComboBox>().Single();
        Need(selector.Items.Count>index,"expected option");
        selector.SelectedIndex=index;
    }
    static async Task Partitions()
    {
        var opening=w.OpenImageAsync(Path.Combine(Root,"sample","Dual.img"));
        await Dialog("选择 APFS 分区");Choice(0);Action("继续");
        await opening;await w.PendingListing;
        var old=w.Current!;
        var oldDigest=old.ComputeHash(old.Find("欢迎使用.txt")!);
        Click(w.VersionButton);
        await Dialog("选择 APFS 分区");Choice(1);Action("继续");
        await Until(()=>w.Current!=old && !w.Veil.IsVisible,"single-volume switch after changing partition");
        await w.PendingListing;
        var current=w.Current!;
        Need(w.Reader!.Active!.Partition==w.Reader.Layout[1] && current.Volume.Uuid!=old.Volume.Uuid &&
            current.ComputeHash(current.Find("欢迎使用.txt")!)!=oldDigest,"same path, different partition and contents");
        opening=w.OpenImageAsync(Path.Combine(Root,"sample","Volumes.apfs"));
        await Dialog("选择 APFS 卷");Choice(1);await Snap("volumes");Action("继续");
        await opening;await w.PendingListing;
        Need(w.Current!.Stats.VisibleFiles==1 && w.Current.Find("打开我.txt")!.Readable,"volume two");
        Click(w.VersionButton);await Dialog("选择 APFS 卷");Choice(0);Action("继续");
        await Until(()=>w.Current!.Stats.ReadableFiles==11 && !w.Veil.IsVisible,"volume one");
        await w.PendingListing;
        Need(w.Current!.Find("打开我.txt")==null && w.Current.ComputeHash(w.Current.Find("欢迎使用.txt")!)==oldDigest,
             "volume switch never mixes both file lists");
        Console.WriteLine("PASS  switch partition, switch volume and verify actual bytes");
    }
    static async Task Density()
    {
        var sw=Stopwatch.StartNew();
        await w.OpenImageAsync(Path.Combine(Root,"sample","CrowdedVersions.apfs"));
        await w.PendingListing;
        w.UpdateLayout();await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.Listing.Items.Count==100000,"dense listing");
        var elapsed=sw.Elapsed.TotalMilliseconds;
        int realized=VisualRows(w.Listing);
        Need(realized is >0 and <160,"virtualized row count "+realized);
        var last=(FileRow)w.Listing.Items[99999];
        w.Listing.ScrollIntoView(last);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);w.UpdateLayout();
        Need(w.Listing.ItemContainerGenerator.ContainerFromItem(last)!=null,"last file realized");
        Need(last.Name.Contains("099999"),"last name");
        await Snap("crowded");
        sw.Restart();
        w.Search.Text="相片";var stale=w.PendingListing;
        w.Search.Text=".jpg";var second=w.PendingListing;
        w.Search.Text="098764";var input=sw.Elapsed.TotalMilliseconds;
        await Task.WhenAll(stale,second,w.PendingListing);
        Need(w.Listing.IsEnabled && !w.CopyButton.IsEnabled && !w.DetailsButton.IsEnabled,"latest search selection reset");
        Need(w.Listing.Items.Count==1 && ((FileRow)w.Listing.Items[0]).Name.Contains("098764"),"stale search suppressed");
        var ms=sw.Elapsed.TotalMilliseconds;
        InputKey(w.Search,Key.Escape);await w.PendingListing;
        Need(w.Listing.Items.Count==100000 && w.Search.Text.Length==0,"clear search Escape");
        w.TypeFilter.SelectedIndex=1;await w.PendingListing;
        Need(w.Listing.Items.Count==100000,"photo filter");
        w.Search.Text=".dng";await w.PendingListing;
        Need(w.Listing.Items.Count==25000,"DNG count");
        Console.WriteLine($"PASS  100,000 files, {realized} actual rows, {elapsed:F0} ms initial, {ms:F0} ms last search incl. debounce, {input:F0} ms input");
        await LargeReferenceList();
        await LargeDiff();
    }
}

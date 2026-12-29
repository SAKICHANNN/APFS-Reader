using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Core;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task MetadataWorkflow()
    {
        await w.OpenImageAsync(Path.Combine(Root,"sample","Metadata.apfs"));await w.PendingListing;
        var c=w.Current!;
        var first=c.Find("原片.raw")!;
        var second=c.Find("精选/入选.raw")!;
        var other=c.Find("相同内容.raw")!;
        Need(c.Stats.MultiNameFiles==1 && w.Listing.Items.Count==6,"metadata sample");
        var task=w.Details(first);
        await Dialog("文件详情");
        var page=(EntryPanel)w.ModalWorkspace.Content;
        Need(page.Overview.Children.OfType<Button>().Single().Content.ToString()!.Contains("可见 3"),"multiple names cue");
        await Snap("meta-overview");
        await Smallest("meta-overview",page.Pages,w.ModalButtons);
        Click(page.Overview.Children.OfType<Button>().Single());
        await Until(()=>page.Paths.IsVisible,"same object paths appear");
        Need(page.Paths.Items.Count==3 && page.Selected==first && !page.Paths.Items.Contains(other) && page.Locate.IsEnabled,
            "linked paths exclude the identical independent file");
        page.Paths.SelectedItem=second;
        await Snap("meta-paths");
        await Smallest("meta-paths",()=>
        {
            var top=page.Paths.TranslatePoint(new Point(),page.Scroll!).Y;
            Need(top>=0 && top+page.Paths.ActualHeight<=page.Scroll!.ViewportHeight,"small list visible without outer scrolling");
        },page.Pages,w.ModalButtons,page.Locate,page.Paths);
        Click(page.Locate);
        await task;await w.PendingListing;
        Need(w.Listing.SelectedItem is FileRow found && found.Entry==second && c==w.Current && w.Listing.Items.Count==1,
            "navigate by selected inode reference");
        await Snap("meta-located");
        w.BrowseScope.SelectedIndex=1;
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.MultipleNames;await w.PendingListing;
        Need(w.Listing.Items.Count==3 && w.Listing.Items.OfType<FileRow>().All(x=>x.Entry.ObjectId==first.ObjectId),
            "matching names in all folders");
        await Snap("meta-filter");
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.LinkCounts;await w.PendingListing;
        Need(w.Listing.Items.Count==1 && ((FileRow)w.Listing.Items[0]).Entry.LinkCountDiffers,"different link counts filter");
        w.TypeFilter.SelectedIndex=0;await w.PendingListing;
        task=w.Details(second);await Dialog("文件详情");page=(EntryPanel)w.ModalWorkspace.Content;
        static bool Field(StackPanel panel,string expected)
            =>panel.Children.OfType<Border>().Select(x=>x.Child).OfType<Grid>()
                .SelectMany(g=>g.Children.OfType<TextBox>()).Any(t=>t.Text==expected);
        page.Pages.SelectedIndex=1;
        Need(Field(page.Times,"2021-01-01T00:00:00.123456789Z") && Field(page.Times,"2024-01-01T00:00:03.999888777Z"),
            "exact UTC values in detail text boxes");
        await Snap("meta-times");
        await Smallest("meta-times",page.Pages,w.ModalButtons);
        page.Pages.SelectedIndex=3;
        Need(Field(page.More,"501") && Field(page.More,"100644  ·  权限 0644"),"UID and mode visible");
        await Snap("meta-flags");Action("关闭");await task;
        task=w.Details(c.Find("观察.txt")!);await Dialog("文件详情");page=(EntryPanel)w.ModalWorkspace.Content;
        page.Pages.SelectedIndex=2;
        Need(page.Paths.Items.Count==1 && page.NamesNote.Text.Contains("不符"),"incomplete counts without invented names");
        await Snap("meta-mismatch");Action("关闭");await task;
        task=w.Details(c.Find("拍摄")!);await Dialog("文件夹详情");page=(EntryPanel)w.ModalWorkspace.Content;
        page.Pages.SelectedIndex=2;
        Need(page.NamesSection.Visibility==Visibility.Collapsed && page.Paths.Items.Count==0,"no directory hard links");
        await Snap("meta-folder");Action("关闭");await task;
        Click(w.VolumeInfoButton);await Dialog("卷详情");
        var volume=(VolumePanel)w.ModalWorkspace.Content;
        volume.Pages.SelectedIndex=2;
        await Snap("meta-count");
        await Smallest("meta-count",volume.Pages,w.ModalButtons);
        Action("关闭");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(w.CloseSource);
        await Until(()=>w.Reader==null,"close metadata volume");
        Need(!w.Veil.IsVisible && w.HomePage.IsVisible,"return from file identity view");
        Console.WriteLine("PASS  live detail, exact timestamps, Unix fields, link selection, independent duplicate, mismatch and directory");
    }
}

using Apfs.Desktop;
using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task<VolumePanel> ShowStorage()
    {
        Click(w.VolumeInfoButton);await Dialog("卷详情");
        var page=(VolumePanel)w.ModalWorkspace.Content;
        page.Pages.SelectedIndex=1;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        return page;
    }
    static async Task SpaceWhileMounted()
    {
        var page=await ShowStorage();
        Need(!page.CheckButton.IsVisible && page.CheckDetail.Text.Contains("先卸载"),"no allocation changes during mount");
        page.Pages.SelectedIndex=4;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(!page.ScanImage.IsVisible && page.ImageDetail.Text.Contains("先卸载"),"no image scan during mount");
        Action("关闭");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    static async Task ImageWorkflow()
    {
        await w.OpenImageAsync(Path.Combine(Root,"udif-tests","test.dmg"));await w.PendingListing;
        Need(w.Reader?.ImageInfo is {Tables:7} && w.Current?.Find("README.md")?.Length==2677,"open DMG in desktop");
        Click(w.VolumeInfoButton);await Dialog("卷详情");
        var page=(VolumePanel)w.ModalWorkspace.Content;
        page.Pages.SelectedIndex=4;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(page.ScanImage.IsVisible && !page.Fingerprints.IsVisible && page.ImageDetail.Text.Contains("展开后"),"DMG card");
        await Snap("dmg");
        Click(page.ScanImage);await Dialog("核对整张镜像");Action("取消");await Dialog("卷详情");
        page=(VolumePanel)w.ModalWorkspace.Content;
        Need(page.Pages.SelectedIndex==4 && w.Reader!.ImageCheck==null,"decline returns to original tab without reading data");
        Click(page.ScanImage);await Dialog("核对整张镜像");Action("开始核对");await Dialog("卷详情");
        page=(VolumePanel)w.ModalWorkspace.Content;
        Need(page.Fingerprints.IsVisible && w.Reader!.ImageCheck is {TablesVerified:7},"image results");
        var box=(TextBox)((Border)page.Reference.Content).Child;
        box.Text=w.Reader!.ImageCheck!.StoredSha256+"AB";
        Need(page.Comparison.Text.Contains("64"),"never silently truncates");
        box.Text=new string('3',64);
        Need(page.Comparison.Text.Contains("不符"),"unknown digest");
        box.Text="2f2dd76cc552082824d42823d076c0d01924ebdb2e0dc5a0a6e5280a17a14613";
        Need(page.Comparison.Text.Contains("镜像文件的摘要相符"),"known file SHA-256");
        box.Text="a82709e4983e2aa5b51f83dc4de78236a01a225c9df1fe3c376f5b210f8e1a9e".ToUpperInvariant();
        Need(page.Comparison.Text.Contains("展开后的摘要相符"),"known logical SHA-256");
        await Snap("dmg-checked");
        await Smallest("dmg",page.Pages,w.ModalButtons);
        Action("关闭");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Console.WriteLine("PASS  direct DMG desktop, verify both scopes, known and inconsistent digests");
    }
    static async Task SparseWorkflow()
    {
        foreach(bool directory in new[]{false,true})
        {
            string kind=directory?"sparsebundle":"sparseimage";
            await w.OpenImageAsync(Path.Combine(Root,"sparse-cases","Timeline."+kind));await w.PendingListing;
            Need(w.Reader?.SparseInfo?.Directory==directory && w.Current?.Stats.ReadableFiles==11 &&
                w.Reader!.ImageCheck==null,"new sparse source without inherited digest");
            Need(w.Alert.IsVisible==directory && (!directory || w.AlertText.Text.Contains("填零")),"bundle zero-fill notice");
            if(directory)await Snap("sparse-browse");
            Click(directory?w.AlertDetail:w.VolumeInfoButton);await Dialog("卷详情");
            var page=(VolumePanel)w.ModalWorkspace.Content;
            Need(page.Pages.SelectedIndex==(directory?4:0),"bundle warning links directly to the image tab");
            page.Pages.SelectedIndex=4;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(page.ScanImage.IsVisible && !page.Fingerprints.IsVisible && page.SparseBar.IsVisible &&
                page.SparseNote.Text.Contains("填零") && page.SparseNote.Text.Contains(directory?"丢失":"未映射") &&
                page.ImageDetail.Text.Contains("逻辑大小") && page.ImageTitle.Text.Contains(directory?"稀疏包":"稀疏镜像"),
                "separate zero-fill and sparse image disclosure");
            await Snap(kind);
            Click(page.ScanImage);await Dialog("核对整张镜像");
            if(directory)await Snap("bundle-consent");
            Action("开始核对");await Dialog("卷详情");
            page=(VolumePanel)w.ModalWorkspace.Content;
            Need(page.Fingerprints.IsVisible && w.Reader!.ImageCheck?.Sparse?.Directory==directory &&
                page.SparseBar.IsVisible,"preserve sparse coverage information");
            var box=(TextBox)((Border)page.Reference.Content).Child;
            box.Text=w.Reader!.ImageCheck!.StoredSha256;
            Need(page.Comparison.Text.Contains(directory?"包成员的摘要相符":"镜像文件的摘要相符"),"stored scope");
            box.Text=new string('0',64);
            Need(page.Comparison.Text.Contains("不符"),"sparse wrong digest");
            box.Text="f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7";
            Need(page.Comparison.Text.Contains("逻辑扇区的摘要相符"),"raw sector digest");
            await Snap(kind+"-checked");
            await Smallest(kind,page.Pages,w.ModalButtons);
            Action("关闭");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        Console.WriteLine("PASS  desktop sparse file and bundle, field scopes, zero-fill disclosure, SHA-256");
    }
    static async Task SpaceWorkflow(bool conflicts)
    {
        var page=await ShowStorage();
        Need(page.CheckButton.IsVisible && w.Current!.SpaceReview==null,"explicit space check action");
        if(!conflicts)
        {
            Click(page.CheckButton);await Dialog("核对分配表");
            await Snap("space-start");
            Action("取消");await Dialog("卷详情");
            page=(VolumePanel)w.ModalWorkspace.Content;
            Need(w.Current!.SpaceReview==null && page.Pages.SelectedIndex==1,"cancel before reading allocation data");
        }
        Click(page.CheckButton);await Dialog("核对分配表");
        Action("开始核对");await Dialog("卷详情");
        page=(VolumePanel)w.ModalWorkspace.Content;
        Need(page.Pages.SelectedIndex==1 && w.Current!.SpaceReview?.Consistent==!conflicts &&
            page.Meter.IsVisible==!conflicts,"reviewed allocation display");
        await Snap(conflicts?"space-conflicts":"space-ok");
        if(conflicts)
        {
            Need(w.AlertText.Text.Contains("拦截 4") && w.TypeFilter.Items.Count==(int)TypeFilterKind.Conflicts+1 &&
                w.TypeFilter.Items[(int)TypeFilterKind.Conflicts].ToString()=="分配冲突","show affected streams and filter");
            await Smallest("space",()=>Click(page.CheckButton),page.CheckButton,page.Pages,w.ModalButtons);
            await Until(()=>w.TypeFilter.SelectedIndex==(int)TypeFilterKind.Conflicts && !w.Veil.IsVisible,"list allocation exclusions");
            await w.PendingListing;
            Need(w.Listing.Items.Count==4 && w.Listing.Items.Cast<FileRow>().All(r=>r.State=="分配冲突" && !r.Entry.Readable),
                "exactly affected paths");
            await Snap("blocked-paths");
        }
        else Action("关闭");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Console.WriteLine("PASS  desktop space review workflow, conflicts="+conflicts);
    }
    static async Task VolumeDetails(bool counters)
    {
        Click(w.VolumeInfoButton);await Dialog("卷详情");
        var page=(VolumePanel)w.ModalWorkspace.Content;
        Need(page.Pages.SelectedIndex==0 && page.Overview.IsVisible && !page.Storage.IsVisible,"volume overview page");
        if(counters)await Snap("volume-details");
        page.Pages.SelectedIndex=1;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(page.Storage.IsVisible && page.Meter.IsVisible==counters,"conditional space meter");
        if(counters)
        {
            Need(page.UsedFraction.Width.Value==205d/1024 && page.FreeFraction.Width.Value==819d/1024,"shared usage fraction");
            await Snap("capacity");
        }
        else await Snap("capacity-unavailable");
        page.Pages.SelectedIndex=2;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(page.Layout.IsVisible && page.Scroll?.ViewportHeight>140,"directory layout page");
        page.Scroll!.ScrollToBottom();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        page.Pages.SelectedIndex=3;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(page.Diagnostic.IsVisible && page.Scroll!.VerticalOffset==0,"diagnostics starts at top");
        if(!counters)
        {
            await Snap("directory-diagnostic");
            await Smallest("diagnostic",()=>Action("查看缺口目录"),page.Pages,w.ModalButtons,w.Dismiss);
        }
        if(counters)Action("关闭");
        else
        {
            await Until(()=>w.TypeFilter.SelectedIndex==(int)TypeFilterKind.Gaps && !w.Veil.IsVisible,"filter action after diagnostics");
            await w.PendingListing;
            Need(w.Listing.Items.Count==1 && ((FileRow)w.Listing.Items[0]).Entry.Name=="相片","diagnostics targets affected directory");
            w.TypeFilter.SelectedIndex=0;await w.PendingListing;
        }
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(!w.Veil.IsVisible && w.ModalWorkspace.Content==null,"detail workspace released");
        Console.WriteLine("PASS  volume summary, usage, diagnostics, tab scrolling and modal return");
    }
}

using System.IO;
using System.Security.Cryptography;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task SegmentWorkflow()
    {
        string dir=Path.Combine(Root,"segment-tests");
        var paths=Enumerable.Range(1,5).Select(i=>Path.Combine(dir,i==1?"Timeline.dmg":$"Timeline.{i:000}.dmgpart")).ToArray();
        Need(MainWindow.IsSegmentSet(paths) && !MainWindow.IsSegmentSet(paths[..1]) &&
            !MainWindow.IsSegmentSet([paths[0],"different.apfs"]) &&
            !MainWindow.IsSegmentSet(Enumerable.Repeat(paths[0],65).ToArray()),"segmented file picker admission");
        await w.OpenSegmentsAsync(paths.Reverse().ToArray());await w.PendingListing;
        var s=w.Reader!;
        Need(s.SegmentFiles.SequenceEqual(paths) && s.ImageInfo is {SegmentCount:5} &&
            s.Active!.Selection.Checkpoint.Xid==20 && s.Catalog!.Stats.ReadableFiles==11,"reorder selected set by segment number");
        Click(w.VolumeInfoButton);await Dialog("卷详情");
        var page=(VolumePanel)w.ModalWorkspace.Content;
        page.Pages.SelectedIndex=4;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        static ComboBox Picker(VolumePanel p)=>Rendered<ComboBox>(p.ImageFacts)
            .Single(x=>AutomationProperties.GetAutomationId(x)=="ImageSegment");
        static ContentControl Detail(VolumePanel p)=>Rendered<ContentControl>(p.ImageFacts)
            .Single(x=>AutomationProperties.GetAutomationId(x)=="ImageSegmentDetail");
        static string Value(ContentControl scope,string name)=>Rendered<TextBox>(scope)
            .Single(x=>AutomationProperties.GetName(x)==name).Text;
        Need(page.ImageTitle.Text.Contains("分段") && page.ImageDetail.Text.Contains("5 个文件") &&
            !page.Fingerprints.IsVisible && Picker(page).Items.Count==5 &&
            Value(Detail(page),"文件位置")==paths[0] && Value(Detail(page),"数据核对").Contains("核对整张"),
            "declared segment order before full verification");
        Click(page.ScanImage);await Dialog("核对整张镜像");Action("开始核对");await Dialog("卷详情");
        page=(VolumePanel)w.ModalWorkspace.Content;
        var picker=Picker(page);
        Need(s.ImageCheck?.Segments.Count==5 && page.Fingerprints.IsVisible && page.Pages.SelectedIndex==4,"verified segmented image tab");
        var input=(TextBox)((Border)page.Reference.Content).Child;
        input.Text="ba4673df204a8fda04351d3a0f15609478e660198173a961d0fa65b7f9ef72db";
        Need(page.Comparison.Text.Contains("按段号拼接的全部文件的摘要相符"),"stored order digest");
        input.Text="f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7";
        Need(page.Comparison.Text.Contains("展开后的摘要相符"),"all expanded sectors");
        for(int i=0;i<5;i++)
        {
            picker.SelectedIndex=i;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var detail=Detail(page);
            Need(Value(detail,"文件位置")==paths[i] && Value(detail,"原文件 SHA-256")==
                Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(paths[i]))) &&
                Value(detail,"存储区 CRC32").Contains("相符"),"per-component path, CRC and independent hash "+i);
        }
        Detail(page).BringIntoView();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Snap("segments-verified");
        await Smallest("segments",page.Pages,w.ModalButtons);
        Action("关闭");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var bad=w.OpenSegmentsAsync(paths[..4]);
        await Dialog("操作没有完成");
        Need(Rendered<TextBlock>(w.ModalContent).Any(x=>x.Text.Contains("段")),"actionable missing segment diagnostic");
        Action("关闭");await bad;
        Need(w.Reader==s && !s.Failed && s.ImageCheck?.Segments.Count==5,"incomplete substitute cannot discard current selection");
        Console.WriteLine("PASS  five-part picker, unfolded and stored digests, per-segment details, failed replacement keeps current session");
    }
}

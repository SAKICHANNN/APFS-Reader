using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Apfs.Export;
namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task BatchWorkflow()
    {
        static IEnumerable<DependencyObject> Nodes(DependencyObject root)
        {
            yield return root;
            for(int i=0;i<VisualTreeHelper.GetChildrenCount(root);i++)
                foreach(var node in Nodes(VisualTreeHelper.GetChild(root,i)))yield return node;
        }
        T Row<T>(string id) where T:FrameworkElement=>Nodes(w.ModalContent).OfType<T>()
            .Single(c=>AutomationProperties.GetAutomationId(c)==id);
        TextBox Input(int n)=>Row<TextBox>("BatchDigest"+n);
        var reader=w.Reader!;
        var catalog=reader.Catalog!;
        var selection=reader.Plan([catalog.Root]);
        string dest=Directory.CreateDirectory(Path.Combine(Root,"batch-ui",Guid.NewGuid().ToString("N"))).FullName;
        CopyResult Save(string path)=>VerifiedCopy.Run(reader.Plan([catalog.Find(path)!]),dest);
        var one=Save("欢迎使用.txt");
        var two=Save("旅行手记");
        var extras=Save("旅行手记/行程表.csv");
        int added=0;
        string[] Pick(string previous)
        {
            Need(added++==0 && previous==one.Folder,"picker receives only previous location");
            return [two.Folder,extras.Folder];
        }
        var task=w.CompareBatches(selection,[new(one.Folder,one.ManifestSha256)],Pick);
        const string start="核对并补拷";
        await Dialog(start);
        await Snap("batches-first");
        Action("添加批次…");await Dialog(start);
        Need(Input(0).Text==one.ManifestSha256 && Input(1).Text=="" && Input(2).Text=="","multiple selected paths");
        Input(1).Text=two.ManifestSha256;
        Input(2).Text=extras.ManifestSha256;
        Click(Row<Button>("Batchup1"));await Dialog(start);
        Need(Input(0).Text==two.ManifestSha256 && Input(1).Text==one.ManifestSha256,"pins follow reorder");
        Click(Row<Button>("Batchremove2"));await Dialog(start);
        Need(File.Exists(extras.Manifest) && Input(0).Text==two.ManifestSha256 && Input(1).Text==one.ManifestSha256,
            "remove from list leaves previous archive intact");
        Input(0).Text=two.ManifestSha256+"oops";
        Action("开始核对");await Dialog(start);
        Need(Input(0).Text.EndsWith("oops") && Input(1).Text==one.ManifestSha256,"invalid pin is never truncated");
        await Snap("batches-invalid");
        Input(0).Text=new string('0',64);
        Action("开始核对");await Dialog("旧批次未能核对",30000);
        Need(Directory.GetDirectories(dest).Length==3,"pinned mismatch has no output");
        Action("返回列表");await Dialog(start);
        Need(Input(0).Text==new string('0',64) && Input(1).Text==one.ManifestSha256,"preserve user input on failure");
        Input(0).Text=two.ManifestSha256;
        await Snap("batches-list");
        await Smallest("batches-list",w.ModalButtons,w.DialogViewport,w.Dismiss);
        Action("开始核对");await Dialog("补拷范围",30000);
        await Snap("batches-plan");
        await Smallest("batches-plan",w.ModalButtons,w.DialogViewport);
        Action("选择补拷位置");
        var left=await task;
        Need(left is {Files:7,Comparison.MatchedFiles:4,Comparison.Pinned:true,Comparison.Warnings:0} &&
            left.Comparison.Batches[0].Receipt==two.ManifestSha256 && left.Comparison.Batches[1].Receipt==one.ManifestSha256,
            "ordered and pinned comparison from UI");
        var save=w.ExecuteCopy(left!,dest);
        await Dialog("本次补拷已核对",60000);Action("关闭");
        var saved=await save;
        var review=w.ReviewBatch(saved.Folder);
        await Dialog("复核副本");Action("开始复核");await Dialog("补拷副本与本批记录一致",30000);
        Need(Nodes(w.ModalContent).OfType<TextBox>().Count(t=>t.Text==one.ManifestSha256 || t.Text==two.ManifestSha256)==2,
            "new audit exposes both historic digests");
        await Snap("batches-audit");Action("关闭");await review;
        var covered=w.CompareBatches(selection,[new(one.Folder),new(two.Folder),new(saved.Folder),new(extras.Folder)]);
        await Dialog(start);Action("开始核对");await Dialog("所选项目与旧副本一致",30000);
        Action("关闭");
        Need(await covered==null && Directory.GetDirectories(dest).Length==4,"no redundant batch");
        var many=Enumerable.Range(0,16).Select(i=>new PreviousBatch(Path.Combine(dest,"display-only-"+i))).ToArray();
        var editing=w.CompareBatches(selection,many);
        await Dialog(start);
        var oversize=new DataObjectPastingEventArgs(new DataObject(DataFormats.UnicodeText,new string('0',4097)),false,
            DataFormats.UnicodeText);
        Input(15).RaiseEvent(oversize);
        Need(oversize.CommandCancelled && Input(15).Text.Length>0,"rejected paste remains invalid");
        Action("开始核对");await Dialog(start);
        var hint=Row<TextBlock>("BatchError15");
        await Until(()=>hint.IsVisible && w.DialogViewport.VerticalOffset>0,"last error is brought into view");
        await Snap("batches-last");
        var point=hint.TranslatePoint(new Point(0,hint.ActualHeight),w.DialogViewport);
        Need(point.Y<=w.DialogViewport.ViewportHeight+1 && point.Y>=hint.ActualHeight-1,
            "last row hint visible without scrolling");
        foreach(string bad in new[]{new string('e',63),new string('a',65),one.ManifestSha256+"\n"+two.ManifestSha256})
        {
            Input(15).Text=bad;
            Action("开始核对");await Dialog(start);
            Need(Row<TextBlock>("BatchError15").IsVisible,"invalid multi digest must not advance");
        }
        Input(15).Clear();
        Need(!Row<TextBlock>("BatchError15").IsVisible,"deliberate clear possible");
        Action("取消");Need(await editing==null && !w.Notification.IsVisible,"no paste warning over next listing");
        Console.WriteLine("PASS  batch list, add, reorder, remove, edited digest, retry, 4+7 coverage and scoped audit");
        await HistoryWorkflow();
        Console.WriteLine("PASS  final input in 16-row list, invalid and overlong paste, explicit clear and cancellation");
    }
}

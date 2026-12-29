using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Export;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task IndependentChecks(bool output)
    {
        var cat=w.Current!;
        var folder=Directory.CreateDirectory(Path.Combine(Root,"review-check",Guid.NewGuid().ToString("N"))).FullName;
        var path=Path.Combine(folder,"相片迁移清单.json");
        var rows=new List<object[]>();
        for(int id=100;id<=111;id++)
        {
            string p="相片/"+(char)('A'+id-100)+".txt";
            var digest=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"payload {id}\n")));
            rows.Add([p,12,id==103?new string('3',64):digest,p,"copied"]);
        }
        var data=JsonSerializer.SerializeToUtf8Bytes(rows);
        var trusted=Convert.ToHexString(SHA256.HashData(data));
        using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write))file.Write(data);
        var load=w.LoadReferenceList(cat.Root,path);
        await Dialog("核对清单路径");Action("预检目录");await load;
        var panel=w.Review;
        await panel.PendingFilter;
        Need(panel.CandidateButton.IsVisible && panel.Current is {Totals.Candidates:3,Totals.Missing:11,
            Totals.Eligible:1,List.Pinned:false},"offer independent checks only for missing exact-path metadata");
        await Snap("independent-list");
        panel.Filter.SelectedIndex=10;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==6,"excluded candidates");
        panel.Filter.SelectedIndex=9;panel.Query.Text="C.";await panel.PendingFilter;
        Need(panel.Entries.Items.Count==1,"original list filter");
        Click(panel.CandidateButton);
        await Until(()=>!w.Veil.IsVisible && panel.Independent!=null,"detached preview");
        await panel.PendingFilter;
        Need(panel.Entries.Items.Count==3 && !panel.ReadButton.IsEnabled && panel.Entries.SelectedItems.Count==0,
            "no implicit choice");
        panel.Query.Text="B.txt";await panel.PendingFilter;
        Click(panel.CandidateButton);
        Need(panel.Chosen().SequenceEqual([2]),"only the filtered candidate");
        Click(panel.ReadButton);await Dialog("确认清单指纹");
        TextBox Pin()=>w.ModalContent.Children.OfType<Border>().Select(b=>b.Child).OfType<TextBox>().Single(t=>!t.IsReadOnly);
        Pin().Text=trusted+"F";
        Need(!w.ModalButtons.Children[1].IsEnabled,"too-long pin");
        Pin().Text=new string('0',64);Action("核对指纹");
        await Dialog("操作没有完成");Action("关闭");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(!panel.Current!.List.Pinned && panel.Independent!.State==ReviewState.Preview,"bad digest gates all reads");
        Click(panel.ReadButton);await Dialog("确认清单指纹");Pin().Text=trusted;Action("核对指纹");
        await Dialog("核对选中的独立记录");Action("取消");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(panel.Independent!.State==ReviewState.Preview,"cancel before reading");
        panel.Query.Clear();await panel.PendingFilter;
        Need(panel.Entries.SelectedItems.Count==0 && !panel.ReadButton.IsEnabled,"filter clears selection");
        Click(panel.CandidateButton);
        Need(panel.Chosen().Order().SequenceEqual([2,3,4]) && !panel.InspectButton.IsEnabled,"explicit multi-selection");
        await Snap("independent-preview");
        await Smallest("independent",panel.BackButton,panel.CandidateButton,panel.Filter,panel.Entries,panel.QueryBox,panel.ReadButton);
        Click(panel.ReadButton);await Dialog("确认清单指纹");Pin().Text=trusted;Action("核对指纹");
        await Dialog("核对选中的独立记录");await Snap("independent-confirm");Action("仅核对");
        await Until(()=>!w.Veil.IsVisible && panel.Independent?.State==ReviewState.Finished,"verify selected");
        await panel.PendingFilter;
        Need(panel.Independent is {Matches:2,Mismatches:1,Errors:0,Rows.Count:3} &&
            panel.Current is {Totals.Missing:11,Totals.Matches:0,List.Pinned:true},"preserve unverified directory counts");
        await Snap("independent-result");
        panel.Filter.SelectedIndex=3;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==1,"mismatch filtered");
        panel.Entries.SelectedIndex=0;Click(panel.InspectButton);await Dialog("独立记录详情");
        await Snap("independent-details");Action("关闭");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(panel.CandidateButton);
        await Until(()=>panel.Independent?.State==ReviewState.Preview,"all hints again");await panel.PendingFilter;
        Need(panel.SwitchButton.IsVisible,"last result available");
        Click(panel.SwitchButton);await panel.PendingFilter;
        Need(panel.Independent?.State==ReviewState.Finished,"restore previous isolated result without rereading");
        if(output)
        {
            var chosen=CandidateReview.Preview(panel.Current!,[2]);
            var operation=w.RunIndependent(chosen,folder);
            await Dialog("独立批次结果",20000);
            await Snap("independent-batch");Action("关闭");await operation;
            await panel.PendingFilter;
            Need(panel.Independent is {Batch.Complete:true,Rows.Count:1,Matches:1},"save subset");
            var job=panel.Independent!.Batch!;
            Need(ArchiveAudit.Run(job.Folder,job.ManifestSha256).Complete,"external batch verification");
            var saving=w.SaveReport(panel.Current!,folder,panel.Independent);
            await Dialog("报告已保存并回读",20000);Action("关闭");
            var report=await saving;
            Need(report.Items==1 && File.ReadLines(report.Path).Count()==3,"independent report scope");
        }
        Click(panel.BackButton);await panel.PendingFilter;
        Need(panel.Independent==null && panel.Query.Text=="C." && panel.Filter.SelectedIndex==9 &&
            panel.Entries.Items.Count==1 && panel.Current!.Totals.Missing==11 && panel.Current.Totals.Matches==0,
            "restore directory search and ordinary counts");
        InputKey(panel.Query,Key.Escape);
        Need(!panel.IsVisible && cat.Find("相片/B.txt")==null,"close independent workflow without inferred path");
        Console.WriteLine("PASS  independent UI, pin mismatch, subset, cancel, mismatch, report scope and preserved ordinary paths");
    }
}

using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Export;
using Apfs.Desktop;

namespace Apfs.DesktopTests;
internal static partial class Program
{
    static async Task LargeReferenceList()
    {
        var catalog=w.Current!;
        var path=Path.Combine(Root,"review-check","100k-"+Guid.NewGuid().ToString("N")+".sha256");
        var digest=new string('a',64);
        using(var file=new FileStream(path,FileMode.CreateNew,FileAccess.Write))
        using(var output=new StreamWriter(file))
            foreach(var child in catalog.Root.Children)output.WriteLine(digest+"  "+child.OriginalName);
        var load=w.LoadReferenceList(catalog.Root,path);
        await Dialog("核对清单路径");
        var watch=System.Diagnostics.Stopwatch.StartNew();
        Action("预检目录");await load;
        var panel=w.Review;
        await panel.PendingFilter;await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);w.UpdateLayout();
        var elapsed=watch.ElapsedMilliseconds;
        Need(panel.Current is {Totals.Count:100000,Totals.Pending:100000,Totals.Compared:0} &&
            panel.Entries.Items.Count==100000,"large list preview");
        int realized=Enumerable.Range(0,200).Count(i=>panel.Entries.ItemContainerGenerator.ContainerFromIndex(i)!=null);
        Need(realized is >0 and <150 && panel.Entries.ItemContainerGenerator.ContainerFromIndex(99999)==null,
            "bounded visual list");
        panel.Entries.ScrollIntoView(panel.Entries.Items[99999]);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);w.UpdateLayout();
        Need(panel.Entries.ItemContainerGenerator.ContainerFromIndex(99999)!=null,"last reference realized");
        await Snap("reference-100k");
        watch.Restart();
        panel.Query.Text=".jpg";var old=panel.PendingFilter;
        panel.Query.Text="999";var later=panel.PendingFilter;
        panel.Query.Text="099999";
        await Task.WhenAll(old,later,panel.PendingFilter);
        Need(panel.Entries.Items.Count==1 && ((ReviewPanel.Row)panel.Entries.Items[0]).Item.Expected.Path.Contains("099999"),
            "correct final search over 100k records");
        Console.WriteLine($"PASS  100,000 references, {elapsed} ms through render, {realized} initial items, {watch.ElapsedMilliseconds} ms search");
        Click(panel.BackButton);
    }
    static async Task ReviewChecks(bool reports)
    {
        var cat=w.Current!;
        var demo=cat.Root.Descendants().Where(f=>f.Readable).ToList();
        var lines=demo.Select((f,i)=>(i==1?new string('0',64):cat.ComputeHash(f))+"  "+f.Path.TrimStart('\\').Replace('\\','/')).ToList();
        lines.Add(new string('1',64)+"  其他/欢迎使用.txt");
        string path=Path.Combine(Root,"review-check",Guid.NewGuid().ToString("N"),"旅行与阅读.sha256");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using(var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write))
        using(var s=new StreamWriter(f))foreach(var line in lines)s.WriteLine(line);
        var load=w.LoadReferenceList(cat.Root,path);
        await Dialog("核对清单路径");
        var input=w.ModalContent.Children.OfType<Border>().Select(b=>b.Child).OfType<TextBox>().Single(t=>!t.IsReadOnly);
        input.Text=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));
        await Snap("reference-load");Action("预检目录");
        await load;
        var panel=w.Review;
        await panel.PendingFilter;
        Need(panel.IsVisible && panel.Current is {State:ReviewState.Preview,List.Pinned:true,Totals.Pending:11,Totals.Missing:1}
            && panel.Entries.Items.Count==12 && !w.Workspace.IsEnabled && !w.SideRail.IsEnabled,"load review without any reads");
        await Snap("reference-preview");
        Click(panel.ReadButton);await Dialog("确认核对范围");
        Action("取消");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(panel.Current?.State==ReviewState.Preview && !w.Veil.IsVisible,"decline without reading");
        Click(panel.ReadButton);await Dialog("确认核对范围");
        w.ModalContent.Children.OfType<CheckBox>().Single().IsChecked=true;
        await Snap("reference-confirm");
        Action("开始核对");
        await Until(()=>!w.Veil.IsVisible && panel.Current?.State==ReviewState.Finished,"content verification",20000);
        await panel.PendingFilter;
        Need(panel.Current is {Repeated:true,AllMatched:false,Totals.Matches:10,Totals.Mismatches:1,Totals.Missing:1,Totals.Pending:0},
            "verified and missing counts");
        await Snap("reference-checked");
        panel.Filter.SelectedIndex=1;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==2,"two issues");
        panel.Query.Text="old";panel.Query.Text="欢迎使用.txt";panel.Query.Text="其他/";
        await panel.PendingFilter;
        Need(panel.Entries.Items.Count==1,"last query wins");
        panel.Entries.SelectedIndex=0;
        Need(panel.Selected?.Outcome==DigestOutcome.Missing && panel.InspectButton.IsEnabled,"selected missing");
        Click(panel.InspectButton);await Dialog("逐项详情");
        Need(w.ModalButtons.Children.Count==1,"no alias fallback or unknown file location");
        Action("关闭");Click(panel.ResetQuery);await panel.PendingFilter;
        await Smallest("reference",panel.Metrics,panel.QueryBox,panel.Filter,panel.Entries,panel.ReadButton,
            panel.InfoButton,panel.BackButton,panel.SaveButton);
        Click(panel.SaveButton);await Dialog("导出核对报告");Action("取消");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if(reports)
        {
            var saving=w.SaveReport(panel.Current!,Path.GetDirectoryName(path)!);
            await Dialog("报告已保存并回读",30000);await Snap("reference-report");
            Action("关闭");
            var report=await saving;
            Need(report.Items==12 && File.ReadLines(report.Path).Count()==14 && panel.Entries.Items.Count==2,
                "report covers hidden rows without clearing the filter");
        }
        Click(panel.InfoButton);await Dialog("清单信息");await Snap("reference-info");Action("关闭");
        panel.Filter.SelectedIndex=6;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==1,"only digest difference");
        panel.Entries.SelectedIndex=0;
        var entry=panel.Selected!.File;
        InputKey(panel.Entries,Key.Enter);await Dialog("逐项详情");await Snap("reference-detail");
        Action("在目录中显示");
        await Until(()=>!panel.IsVisible && w.Listing.SelectedItem is FileRow item && item.Entry==entry,"locate exact file");
        Click(w.ReviewButton);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(panel.IsVisible && panel.Current?.State==ReviewState.Finished && panel.Selected?.File==entry,"review retained");
        InputKey(panel.Entries,Key.Escape);
        Need(!panel.IsVisible && w.Workspace.IsEnabled && w.SideRail.IsEnabled,"back to browser");
        await w.Go(cat.Root);
        Console.WriteLine("PASS  desktop reference preview, cancellation, verify, filter race, details, exact navigation and return");
    }
}

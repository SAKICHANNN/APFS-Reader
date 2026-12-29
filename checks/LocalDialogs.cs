using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Core;
using Apfs.Desktop;
using Apfs.Export;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task LocalDialogs(bool reports)
    {
        var cat=w.Current!;
        var panel=w.Local;
        string parent=Path.Combine(Root,"local-ui",Guid.NewGuid().ToString("N"));
        string folder=Path.Combine(parent,"拾光档案 · 资源管理器副本");
        Directory.CreateDirectory(folder);
        int files=0;
        foreach(var e in cat.Root.Descendants())
        {
            string path=Path.Combine(folder,e.Path.TrimStart('\\'));
            if(e.IsFolder){Directory.CreateDirectory(path);continue;}
            Need(e.Readable && e.Length<65536,"known demo payload");
            if(e.Name=="采访提纲.md")continue;
            byte[] data=new byte[e.Length];
            cat.Read(e,0,data);
            if(e.Name=="海岸日记.txt")data[0]^=1;
            if(e.Name=="行程表.csv")data=data[..^1];
            using var output=new FileStream(path,FileMode.CreateNew);
            output.Write(data);
            files++;
        }
        Need(files==10 && w.LocalButton.IsEnabled,"synthetic local set");
        w.Listing.UnselectAll();
        Click(w.LocalButton);await Dialog("对照本地副本");Action("取消");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(!panel.IsVisible && panel.Current==null,"cancel before local file picker");
        await w.LocalPreview(cat.Root,folder);
        await panel.PendingFilter;
        Need(panel.IsVisible && !w.SideRail.IsEnabled && panel.Current is
            {State:ReviewState.Preview,Eligible:9,Totals.Missing:1,Totals.SizeMismatches:1} &&
            panel.Entries.Items.Count==15,"metadata-only scope and totals");
        await Snap("local-preview");
        await Smallest("local-preview",panel.Entries,panel.Metrics,panel.ReadButton,panel.ChangeButton,panel.SaveButton);
        Need(panel.SubsetButton.IsVisible,"ordinary preflight shows eligible subsets");
        Click(panel.SubsetButton);await Dialog("选择另存范围");
        Need(w.ModalContent.Children.OfType<CheckBox>().Count()==2 &&
            !((Button)w.ModalButtons.Children[1]).IsEnabled,"no implicit selections, no pending data");
        Action("取消");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(panel.InfoButton);await Dialog("本地副本核对范围");Action("关闭");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(panel.ChangeButton);await Dialog("对照本地副本");Action("取消");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(panel.ReadButton);await Dialog("核对本地副本正文");
        var once=w.ModalContent.Children.OfType<TextBlock>().Single(t=>t.Text.StartsWith("APFS 预计"));
        string old=once.Text;
        w.ModalContent.Children.OfType<CheckBox>().Single().IsChecked=true;
        Need(old!=once.Text,"read estimate reflects repeat");
        await Snap("local-confirm");
        await Smallest("local-confirm",()=>
        {
            var budget=once.TranslatePoint(new Point(),w.DialogViewport);
            Need(budget.Y>=0 && budget.Y+once.ActualHeight<=w.DialogViewport.ViewportHeight,
                "complete read estimate visible before scrolling");
        },w.ModalButtons,w.DialogViewport,w.Dismiss);
        Action("取消");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(panel.Current!.State==ReviewState.Preview && panel.Current.Totals.Matches==0,"declining never hashes data");
        ((RadioButton)panel.Scopes.Children[1]).IsChecked=true;
        await panel.PendingFilter;
        Need(panel.Entries.Items.Count==9,"pending files");
        Click(panel.ReadButton);await Dialog("核对本地副本正文");
        w.ModalContent.Children.OfType<CheckBox>().Single().IsChecked=true;
        Action("开始核对");
        await Until(()=>panel.Current?.State==ReviewState.Finished && !w.Veil.IsVisible,"local verification",30000);
        await panel.PendingFilter;
        Need(panel.Current is {Repeat:true,Totals.Matches:8,Totals.Mismatches:1,Totals.Missing:1,Totals.SizeMismatches:1,
            Totals.Pending:0} && panel.Entries.Items.Count==15 && panel.Count.Text.Contains("含 4 个目录"),
            "all visible data, directory count, preview-only filter reset");
        await Snap("local-result");
        ((RadioButton)panel.Scopes.Children[3]).IsChecked=true;
        await panel.PendingFilter;
        Need(panel.Entries.Items.Count==2,"content and length differences");
        await Smallest("local-result",panel.Metrics,panel.QueryBox,panel.ReadButton,panel.DetailsButton,panel.SubsetButton,panel.Entries);
        var journal=panel.Entries.Items.Cast<LocalPanel.Line>().Single(row=>row.Item.Status==LocalStatus.Mismatch);
        panel.Query.Text="unlikely path";panel.Query.Text=journal.Item.SourceHash![..10].ToUpperInvariant();
        await panel.PendingFilter;
        Need(panel.Entries.Items.Count==1,"hash fragment filter ignores obsolete input");
        var choice=w.ChooseLocalScope(panel.Current!);
        await Dialog("选择另存范围");
        var categories=w.ModalContent.Children.OfType<CheckBox>().ToArray();
        Need(categories.Length==3 && categories.All(b=>b.IsChecked==false),"filters do not silently select");
        foreach(var option in categories)option.IsChecked=true;
        Need(w.ModalContent.Children.OfType<TextBlock>().Any(t=>t.Text.StartsWith("已选 3 个文件")),"combined byte estimate");
        await Snap("local-categories");
        await Smallest("local-categories",categories[0],categories[2],w.ModalButtons);
        categories.Single(c=>c.Tag is LocalSelection.Length).IsChecked=false;
        Action("查看复制量");
        await Dialog("从 APFS 另存副本",30000);await Snap("local-subset-confirm");
        Action("选择目标文件夹");
        var exact=await choice;
        Need(exact is {Files:2,Folders:0,FromLocalReview:true} &&
            exact.Items.All(e=>e.Name is "海岸日记.txt" or "采访提纲.md"),"explicit two even under one-row filter");
        if(reports)
        {
            var copy=w.ExecuteCopy(exact!,parent);
            await Dialog("所选文件已复制并核对",30000);await Snap("local-subset-saved");Action("关闭");
            var result=await copy;
            Need(result is {Complete:true,VerifiedFiles:2} && ArchiveAudit.Run(result.Folder,result.ManifestSha256).Complete &&
                Directory.EnumerateFiles(folder,"*",SearchOption.AllDirectories).Count()==10 &&
                panel.Current!.Totals.Mismatches==1 && panel.Entries.Items.Count==1,
                "save chosen to fresh batch, keep old observations and files");
        }
        panel.Entries.SelectedIndex=0;
        InputKey(panel.Entries,Key.Enter);
        await Dialog("正文不同");await Snap("local-detail");Action("关闭");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(panel.SaveButton);await Dialog("导出本地副本报告");Action("取消");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if(reports)
        {
            var save=w.SaveLocalReport(panel.Current!,parent);
            await Dialog("报告已保存并回读",30000);Action("关闭");
            var receipt=await save;
            Need(receipt.Items==15 && File.ReadAllLines(receipt.Path).Length==17 && panel.Entries.Items.Count==1,
                "all rows saved, filter kept");
        }
        Click(panel.ReadButton);await Dialog("重新预检本地副本");Action("取消");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(panel.Current!.State==ReviewState.Finished && panel.Selected==journal.Item,"cancel re-preview preserves state");
        Click(panel.DetailsButton);await Dialog("正文不同");Action("定位源项目");
        await Until(()=>!panel.IsVisible && w.Listing.SelectedItem is FileRow {Entry.ObjectId:41},"locate matched source");
        Need(w.Workspace.IsEnabled && w.LocalButton.IsEnabled,"back to source");
        Click(w.LocalButton);
        Need(panel.IsVisible && panel.Selected==journal.Item,"restore prior selection");
        InputKey(panel.Query,Key.Escape);await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(!panel.IsVisible && w.Workspace.IsEnabled && w.SideRail.IsEnabled,"escape local view");
        await w.Go(cat.Root);
        await Smallest("local-button",w.LocalButton,w.DiffButton,w.TypeFilter,w.ReviewButton,w.VolumeInfoButton);
        Console.WriteLine("PASS  ordinary copy UI, confirmation, repeat estimates, differences, filters, complete report and navigation");
    }
}

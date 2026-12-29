using Apfs.Core;
using Apfs.Desktop;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task IdentityLocalCheck(Entry weak)
    {
        var panel=w.Local;
        Need(weak.Readable && weak.Length==12,"known constrained payload");
        var folder=Directory.CreateDirectory(Path.Combine(Root,"local-ui",Guid.NewGuid().ToString("N")));
        var file=Path.Combine(folder.FullName,"独立对照.txt");
        var content=new byte[weak.Length];
        w.Current!.Read(weak,0,content);
        using(var target=new FileStream(file,FileMode.CreateNew))target.Write(content);
        await w.LocalPreview(weak,file);await panel.PendingFilter;
        Need(panel.Current?.Totals is {Pending:1,NameReview:1,Attention:1} &&
            ((RadioButton)panel.Scopes.Children[5]).Tag.ToString()=="0","name reminder is not a blocked file");
        Click(panel.ReadButton);await Dialog("核对本地副本正文");
        Need(Rendered<TextBlock>(w.ModalContent).Any(x=>x.Text.Contains("另行核对名称或归属")),"preflight name warning");
        Action("开始核对");
        await Until(()=>!w.Veil.IsVisible && panel.Current is {AllVisibleMatch:true},"verify independent name");
        await panel.PendingFilter;
        Need(panel.StateTitle.Text=="正文一致 · 核对名称" && panel.Hint.Text.Contains("待核对 1 项") &&
            panel.Current?.Totals is {Matches:1,NameReview:1,Blocked:0,Different:0} &&
            !panel.SubsetButton.IsVisible,"matched bytes plus distinct advisory, not eligible to re-copy");
        panel.Filter.SelectedItem="名称与归属";await panel.PendingFilter;
        var found=panel.Entries.Items.OfType<LocalPanel.Line>().Single();
        Need(found.NameHintVisible==Visibility.Visible && found.NameHint=="归属待核对" && found.Label=="正文一致",
            "filter and secondary text for name warning");
        panel.Entries.SelectedItem=found;
        await Snap("local-name");
        await Smallest("local-name",panel.Filter,panel.DetailsButton,panel.StateTitle);
        Click(panel.DetailsButton);await Dialog("正文一致");
        Need(Rendered<TextBlock>(w.ModalContent).Any(x=>x.Text.Contains(weak.IdentityNotice!)) &&
            Rendered<TextBox>(w.ModalContent).Any(x=>x.Text.Contains("独立对照.txt")),"identity reason and chosen target");
        await Snap("local-name-details");
        Action("关闭");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(panel.BackButton);
        Need(!panel.IsVisible && w.Current!=null,"return from identity comparison");
        Console.WriteLine("PASS  local body match, name advisory and independent filter counts");
    }
    static async Task IdentityWorkflow(bool write)
    {
        await w.OpenImageAsync(Path.Combine(Root,"sample","IdentityWarnings.apfs"));
        await w.PendingListing;
        var c=w.Current!;
        Need(c.Stats is {AmbiguousPaths:2,IdentityNotices:2,PathsToReview:4} &&
            w.AlertText.Text.Contains("2 条") && w.AlertText.Text.Contains("名称与归属"),"name warning counts before mount");
        var weak=c.Find("待核对.txt")!;
        var blocked=c.Find("受影响/冲突乙.txt")!;
        var healthy=c.Find("受影响/正常同级.txt")!;
        Need(weak is {IdentityNotice:not null,Readable:true} && blocked is {Kind:EntryKind.Ambiguous,Readable:false}
            && !MainWindow.SafeDrivePath(weak) && !MainWindow.SafeDrivePath(blocked)
            && MainWindow.SafeDrivePath(healthy),"only safe file names are eligible for drive path copying");
        w.BrowseScope.SelectedIndex=1;
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.Identity;
        await w.PendingListing;
        FileRow[] found=[.. w.Listing.Items.Cast<FileRow>()];
        Need(w.AlertText.Text.Contains("名称与归属") && found.Length==4 && found.All(x=>x.Entry.NeedsNameReview) &&
            found.Count(x=>x.State=="路径冲突" && x.Entry.ObjectId==0 && x.Note.Contains("冲突"))==2 &&
            found.Count(x=>x.State=="名称待核对" && x.Entry.Readable && x.Note.Contains("父目录"))==2,
            "identity filter includes blocked and advisory names across folders");
        w.Listing.SelectedItem=found.Single(x=>x.Entry==weak);
        await Snap("identity");
        await Smallest("identity",w.Listing,w.TypeFilter,w.CloseSource);
        var action=w.Details(blocked);
        await Dialog("文件详情");
        Need(!w.ModalButtons.Children.OfType<Button>().Any(x=>x.Content?.ToString() is "计算哈希" or "校验复制…" or "对照副本…"),
            "no body operations for a conflicting slot");
        await Snap("identity-blocked");Action("关闭");await action;
        action=w.Details(weak);
        await Dialog("文件详情");
        var panel=(EntryPanel)w.ModalWorkspace.Content;
        Need(panel.Overview.Children[0] is TextBlock hint && hint.Text.Contains(weak.IdentityNotice!) &&
            hint.Text.Contains("另行核对"),"advisory shown before file facts");
        await Snap("identity-check");
        await Smallest("identity-check",panel.Pages,w.ModalButtons);
        Action("计算哈希");await Dialog("选择要核对的数据");Action("主数据");
        await Dialog("两次读取一致");
        Need(w.ModalContent.Children.OfType<TextBlock>().Any(x=>x.Text.Contains(weak.IdentityNotice!)),
            "matching hashes cannot erase a directory identity warning");
        await Snap("identity-hash");Action("关闭");await action;
        action=w.Details(weak);await Dialog("文件详情");Action("校验复制…");
        await Dialog("检查复制范围");
        Need(w.ModalContent.Children.OfType<TextBlock>().Any(x=>x.Text.Contains("名称与归属")),
            "copy scope explains how to inspect questionable names");
        await Snap("identity-scope");Action("取消");await action;
        if(write)
        {
            var target=Path.Combine(Root,"window-copy");Directory.CreateDirectory(target);
            var plan=w.Reader!.Plan([weak]);
            var copy=w.ExecuteCopy(plan,target);
            await Dialog("内容已核对，请复查名称与归属",30000);
            Need(w.ModalContent.Children.OfType<TextBlock>().Any(x=>x.Text.Contains("2 项内容核对通过")),
                "body and independent fork warnings on copy");
            await Snap("identity-copy");Action("关闭");var saved=await copy;
            Need(saved is {Complete:true,IdentityWarnings:2,VerifiedBytes:29},"identity copy result");
            var review=w.ReviewBatch(saved.Folder);await Dialog("复核副本");Action("开始复核");
            await Dialog("内容相符，请复查名称与归属");await Snap("identity-audit");
            Action("关闭");await review;
            var compare=w.CompareBatch(plan,saved.Folder);await Dialog("核对并补拷");Action("开始核对");
            await Dialog("内容相符，请复查名称与归属");Action("关闭");
            Need(await compare==null,"prior warnings retained without a redundant copy");
        }
        await IdentityLocalCheck(weak);
        w.TypeFilter.SelectedIndex=(int)TypeFilterKind.Issues;
        await w.PendingListing;
        Need(w.Listing.Items.Count==2 && w.Listing.Items.OfType<FileRow>().All(r=>!r.Entry.Readable),
            "unreadable filter keeps its original meaning");
        w.TypeFilter.SelectedIndex=0;await w.PendingListing;
        w.BrowseScope.SelectedIndex=0;await w.PendingListing;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(w.CloseSource);
        await Until(()=>w.Reader==null && w.HomePage.IsVisible,"close identity listing");
        Console.WriteLine("PASS  mixed directory identities, scope, details, drive path eligibility and digest warnings");
    }
}

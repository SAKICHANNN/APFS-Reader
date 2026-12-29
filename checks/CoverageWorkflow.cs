using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Export;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task CompactCoverage(string key,CoveragePanel panel)
    {
        var size=(w.MinWidth,w.MinHeight,w.Width,w.Height);
        try
        {
            w.MinWidth=760;w.MinHeight=480;
            await SetSize(760,480);
            await Snap("tiny-"+key);
            foreach(var view in new FrameworkElement[]{panel.Scope,panel.Status,panel.Hint,panel.Filter,panel.BatchButton,
                panel.QueryBox,panel.Inspect,panel.Header,panel.Entries,w.Dismiss,w.ModalButtons})
            {
                var bounds=view.TransformToAncestor(w.LayoutRoot).TransformBounds(new Rect(new Point(),view.RenderSize));
                Need(view.IsVisible && bounds.Left>=-1 && bounds.Top>=-1 && bounds.Right<=w.LayoutRoot.ActualWidth+1 &&
                    bounds.Bottom<=w.LayoutRoot.ActualHeight+1 && bounds.Height>10 && bounds.Width>15,"coverage layout "+key+" "+view.Name);
            }
            Need(panel.Entries.ActualHeight>=52,"room for a result row in compact coverage");
        }
        finally
        {
            w.MinWidth=size.MinWidth;w.MinHeight=size.MinHeight;
            await SetSize(size.Width,size.Height);
        }
    }

    static async Task CoverageWorkflow()
    {
        await BatchSelectionChecks();
        const string welcome="欢迎使用.txt",list="多批复核",preview="多批复核 · 记录预检",caution="列出路径已匹配，仍有提示";
        const string receipt="核对记录.jsonl";
        static T Find<T>(string id) where T:FrameworkElement=>Rendered<T>(w.ModalContent).Single(c=>AutomationProperties.GetAutomationId(c)==id);
        static ComboBox Baseline()=>Find<ComboBox>("CoverageBaseline");
        static async Task<CoveragePanel> Board(string title)
        {
            await Dialog(title,45000);
            var panel=(CoveragePanel)w.ModalWorkspace.Content;
            await panel.PendingFilter;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            return panel;
        }
        static async Task Read(bool repeat,bool all)
        {
            Action("复核副本…");await Dialog("确认复核范围");
            Find<CheckBox>("CoverageRepeat").IsChecked=repeat;
            Find<CheckBox>("CoverageAll").IsChecked=all;
            Action("开始复核");
        }

        Click(w.AuditButton);await Dialog("选择复核方式");await Snap("audit-choice");
        Action("取消");await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

        var reader=w.Reader!;
        var tree=reader.Catalog!;
        string home=Directory.CreateDirectory(Path.Combine(Root,"batch-ui",Guid.NewGuid().ToString("N"))).FullName;
        var one=VerifiedCopy.Run(reader.Plan([tree.Find(welcome)!]),home);
        var all=VerifiedCopy.Run(reader.Plan([tree.Root]),home);
        Need(one.Complete && all.Complete,"independent desktop batches");
        string empty=Path.Combine(home,"missing");
        Directory.CreateDirectory(Path.Combine(empty,"文件"));
        File.Copy(one.Manifest,Path.Combine(empty,receipt),false);
        var input=new PreviousBatch[]{new(empty,one.ManifestSha256),new(all.Folder,all.ManifestSha256)};
        var editing=w.ReviewBatches(input);
        await Dialog(list);
        Baseline().SelectedIndex=1;
        Click(Find<Button>("Batchup1"));await Dialog(list);
        Need(Baseline().SelectedIndex==2 && Find<TextBox>("BatchDigest1").Text==one.ManifestSha256,
            "baseline and trusted digest follow reorder");
        Click(Find<Button>("Batchremove1"));await Dialog(list);
        Need(Baseline().SelectedIndex<0,"removed baseline cannot expand scope");
        Action("预检记录");await Dialog(list);
        Need(Baseline().SelectedIndex<0,"missing baseline blocks preflight");
        Action("取消");Need(await editing==null,"cancel before preview");

        int folders=Directory.GetDirectories(home).Length;
        var job=w.ReviewBatches(input,reportLocation:()=>home);
        await Dialog(list);await Snap("coverage-setup");
        Find<TextBox>("BatchDigest0").Text=new string('0',64);
        Action("预检记录");await Dialog("未能合并记录",30000);
        Action("返回列表");await Dialog(list);
        Need(Find<TextBox>("BatchDigest0").Text==new string('0',64),"invalid expected digest kept for correction");
        Find<TextBox>("BatchDigest0").Text=one.ManifestSha256;
        Action("预检记录");
        var panel=await Board(preview);
        Need(panel.Current is {State:ReviewState.Preview,Totals.Files:11,Totals.FirstReads:0,Totals.MissingChecks:0,
            Totals.Folders:4,Totals.Pending:15} && panel.Entries.Items.Count==15,"preview does not check missing files");
        Need(w.Reader==reader && reader.Mount==null && Directory.GetDirectories(home).Length==folders,"no new job or implicit mount");
        await Snap("coverage-plan");await CompactCoverage("coverage-plan",panel);
        Click(panel.BatchButton);await Dialog("批次与历史记录");
        var items=Rendered<Expander>(w.ModalContent).ToArray();
        Need(items.Length==2,"two receipt evidence panels");
        items[0].IsExpanded=true;items[0].BringIntoView();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(Rendered<TextBox>(w.ModalContent).Any(x=>x.Text==one.ManifestSha256),"receipt hash visible on expansion");
        await Snap("coverage-batches");Action("返回");panel=await Board(preview);
        panel.Filter.SelectedIndex=11;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==1,"repeated candidates filter");
        panel.Entries.SelectedIndex=0;
        Action("复核副本…");await Dialog("确认复核范围");
        await Snap("coverage-confirm");await Smallest("coverage-confirm",w.DialogViewport,w.ModalButtons);
        Action("返回");panel=await Board(preview);
        Need(panel.Current!.Totals.FirstReads==0 && panel.Filter.SelectedIndex==11,"back keeps preview without payload reads");
        await Read(true,true);
        panel=await Board(caution);
        var review=panel.Current!;
        Need(review is {State:ReviewState.Finished,AllListedCovered:true,HasWarnings:true,Repeated:true,AllCopies:true,
            Totals.Covered:15,Totals.Fallbacks:1,Totals.MissingChecks:1,Totals.Rechecked:15,Totals.SecondReads:11,
            Totals.PendingChecks:0,Totals.AwaitingRecheck:0},"separate fallback observations, all rows checked despite filter");
        Need(panel.Selected is {ChosenBatch:2,Issue:true,Status:CoverageStatus.Covered},"preserve selection despite fallback");
        panel.Filter.SelectedIndex=0;await panel.PendingFilter;
        await Snap("coverage-finished");await CompactCoverage("coverage-finished",panel);
        panel.Query.Text="does-not-match";var old=panel.PendingFilter;
        panel.Query.Text=welcome;
        await Task.WhenAll(panel.PendingFilter,old);
        Need(panel.Entries.Items.Count==1,"new query cancels older search");
        panel.Filter.SelectedIndex=5;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==1,"failed occurrence visible even when the path has a match");
        panel.Entries.SelectedIndex=0;
        Click(panel.Inspect);await Dialog("副本核对明细");
        var candidates=Rendered<Expander>(w.ModalContent).ToArray();
        Need(candidates.Length==2 && candidates[1].IsExpanded,"chosen candidate expanded");
        candidates[0].IsExpanded=true;await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Snap("coverage-detail");await Smallest("coverage-detail",w.DialogViewport,w.ModalButtons);
        Action("返回");panel=await Board(caution);
        Need(panel.Query.Text==welcome && panel.Filter.SelectedIndex==5 && panel.Selected?.ChosenBatch==2,"detail returns to prior list");
        panel.Query.Text=panel.Selected!.Digest!;await panel.PendingFilter;
        Need(panel.Entries.Items.Count==1,"digest search");
        Action("保存报告…");await Dialog("报告已保存并回读",60000);
        string[] shown=Rendered<TextBox>(w.ModalContent).Select(t=>t.Text).ToArray();
        string path=shown.Single(x=>x.StartsWith(home+Path.DirectorySeparatorChar,StringComparison.Ordinal));
        Need(Path.GetFullPath(path).StartsWith(home+Path.DirectorySeparatorChar,StringComparison.Ordinal) &&
            File.ReadAllLines(path).Length==17 && shown.Contains(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))),
            "all 15 paths saved, independent report hash verified despite single visible row");
        Action("关闭");await Board(caution);Action("关闭");
        Need(await job==review && w.Card.MaxWidth==570 && w.Card.VerticalAlignment==VerticalAlignment.Center &&
            w.Reader==reader && !w.Veil.IsVisible,"modal ownership released");
        var subset=w.ReviewBatches([new(all.Folder,all.ManifestSha256),new(one.Folder,one.ManifestSha256)]);
        await Dialog(list);Baseline().SelectedIndex=2;
        Action("预检记录");panel=await Board(preview);
        Need(panel.Current is {Baseline:2,Totals.Count:1},"baseline limits scope");
        await Read(false,true);
        panel=await Board("列出路径均已匹配");
        Need(panel.Current is {HasWarnings:false,Totals.FirstReads:2,Totals.SecondReads:0,Totals.Covered:1,
            Totals.Rechecked:2} && panel.Current.Rows[0].ChosenBatch==1,"two confirmed copies, one path");
        await Snap("coverage-clean");Action("调整批次");await Dialog(list);
        var completed=panel.Current;
        Need(Baseline().SelectedIndex==2,"baseline retained on edit");
        Baseline().IsDropDownOpen=true;
        InputKey(Baseline(),Key.Escape);
        Need(!Baseline().IsDropDownOpen && w.Veil.IsVisible,"Escape closes the baseline dropdown first");
        Baseline().SelectedIndex=0;
        Action("取消");
        var restored=await Board("列出路径均已匹配");
        Need(ReferenceEquals(panel,restored) && ReferenceEquals(completed,restored.Current) &&
            restored.Current?.Baseline==2,"cancelled edits preserve result and baseline without reading again");
        panel.Filter.IsDropDownOpen=true;
        InputKey(panel.Filter,Key.Escape);
        Need(!panel.Filter.IsDropDownOpen && w.Veil.IsVisible,"Escape closes the result filter first");
        Need(w.HandleOverlayKey(Key.Escape,ModifierKeys.None,true) && ReferenceEquals(w.ModalWorkspace.Content,panel),
            "auto repeat after cancellation cannot dismiss the next dialog");
        panel.Query.Text=welcome;
        await panel.PendingFilter;
        w.Dismiss.Focus();
        Need(w.HandleOverlayKey(Key.F,ModifierKeys.Control,false) && panel.Query.IsKeyboardFocused &&
            panel.Query.SelectedText==welcome,"Ctrl+F searches from dialog chrome");
        Action("调整批次");await Dialog(list);
        Need(Baseline().SelectedIndex==2,"discarded baseline does not reappear");
        Find<TextBox>("BatchDigest1").Text=new string('b',64);
        Action("预检记录");await Dialog("未能合并记录");Action("关闭");
        restored=await Board("列出路径均已匹配");
        Need(ReferenceEquals(completed,restored.Current) && restored.Query.Text==welcome,"failed edits preserve result and query");
        Action("调整批次");await Dialog(list);Baseline().SelectedIndex=0;Action("预检记录");
        panel=await Board(preview);
        Need(panel.Current is {Baseline:null,Totals.Count:15} && panel.Query.Text=="" &&
            restored.Current==null,"new valid scope replaces old report");
        Action("关闭");await subset;

        var lines=File.ReadAllLines(one.Manifest).Select(x=>JsonNode.Parse(x)!.AsObject()).ToArray();
        var row=lines.Single(x=>x["type"]!.GetValue<string>()=="verified");
        foreach(string property in new[]{"first","second","readback"})row[property]=new string('a',64);
        string changed=Path.Combine(home,"conflicting");
        Directory.CreateDirectory(Path.Combine(changed,"文件"));
        string bad=Path.Combine(changed,receipt);
        using(var output=new StreamWriter(new FileStream(bad,FileMode.CreateNew,FileAccess.Write)){NewLine="\n"})
            foreach(var line in lines)output.WriteLine(line.ToJsonString());
        var conflict=w.ReviewBatches([new(one.Folder,one.ManifestSha256),new(changed)]);
        await Dialog(list);Action("预检记录");panel=await Board(preview);
        Need(panel.Current is {Totals.Conflicts:1,Totals.Pending:0,Totals.FirstReads:0} &&
            !w.ModalButtons.Children.OfType<Button>().Any(b=>b.Content?.ToString()=="复核副本…"),"no payload action for conflicts");
        await Snap("coverage-conflict");Action("关闭");await conflict;
        Need(File.Exists(one.Manifest) && File.Exists(all.Manifest) &&
            !Directory.EnumerateFileSystemEntries(Path.Combine(empty,"文件")).Any(),"original batches retained");
        Console.WriteLine("PASS  WPF offline coverage setup, baseline identity, search, fallback, details, multiple reads, report and conflict");
    }
}

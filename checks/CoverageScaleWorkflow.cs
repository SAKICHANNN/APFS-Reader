using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Export;
using JournalSource=Apfs.Core.ImageSource;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Only the six complete journals emitted by Suite.CoverageScaleTests.
    // The seventh, deliberately over-budget input is never opened. No glob,
    // folder picker, payload, source session, report or system clipboard.
    static PreviousBatch[] PinScaleJournals(string id,List<JournalSource> pins)
    {
        (int Length,string Digest)[] expected=[
            (17091452,"6B6BF985B49FDE1414833B0344BCCC5CD90CFE7809537868899F7D6BCCE0E124"),
            (17100452,"6E991A7544B5DB0111E8C72735772C18FE569A70B4569BBF00AEECC1E15F714D"),
            (17101452,"ADC3495280A0839DC9F3BEB56CD0C66E8A5ADF407BC60E6B0CABFAE480CDBB1B"),
            (17126452,"0F5CFA888FB8CA70D1573C9D8DDC274B819CC8311EC63E4CF5D28BA84FF3B775"),
            (17150452,"798AEEE7444D6412CBAF2465609F2DF903BBF7B9FED8195BB332EEBB7C8D21E5"),
            (17150452,"25660013775BCA708A70720D2FA0160DA19DBD5F1F7E303196F15FF9AD7A2D5E")];
        var inputs=new PreviousBatch[expected.Length];
        byte[] buffer=new byte[65536];
        for(int i=0;i<expected.Length;i++)
        {
            var folder=Path.Combine(Root,"coverage-scale",id,$"batch-{i+1}");
            // ImageSource is the read-only file boundary, not an APFS opener.
            // It pins every directory, rejects reparse points, placeholders
            // and hard links, and keeps the file read-only during the UI test.
            var journal=new JournalSource(Path.Combine(folder,"核对记录.jsonl"));
            pins.Add(journal);
            if(journal.Length!=expected[i].Length)throw new InvalidDataException($"Unexpected batch {i+1} length.");
            using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int rows=0;
            for(long offset=0;offset<journal.Length;)
            {
                var data=buffer.AsSpan(0,(int)Math.Min(buffer.Length,journal.Length-offset));
                journal.Read(offset,data);
                sha.AppendData(data);
                rows+=data.Count((byte)'\n');
                offset+=data.Length;
            }
            if(rows!=50_002 || Convert.ToHexString(sha.GetHashAndReset())!=expected[i].Digest)
                throw new InvalidDataException($"Unexpected batch {i+1} lines or digest.");
            inputs[i]=new(folder,expected[i].Digest);
        }
        return inputs;
    }

    // Opt-in only, from the hidden window before opening any source.
    static async Task CoverageScaleWorkflow()
    {
        const string key="APFS_READER_COVERAGE_SCALE_ID";
        string? id=Environment.GetEnvironmentVariable(key);
        if(!OperatingSystem.IsWindows() || !Guid.TryParseExact(id,"N",out var guid) || id!=guid.ToString("N") ||
            guid==Guid.Empty)throw new ArgumentException($"Set {key} to a single lowercase GUID in N format.");
        Need(w.Reader==null && !w.Veil.IsVisible,"isolated stress window");
        var pins=new List<JournalSource>();
        var size=(w.MinWidth,w.MinHeight,w.Width,w.Height);
        try
        {
            var time=Stopwatch.StartNew();
            var inputs=await Task.Run(()=>PinScaleJournals(id,pins));
            Console.WriteLine($"FIXTURE  6 pinned journals, 50002 lines each, {time.ElapsedMilliseconds} ms");
            await StressCoveragePreview(inputs);
        }
        finally
        {
            foreach(var file in pins)file.Dispose();
            w.MinWidth=size.MinWidth;w.MinHeight=size.MinHeight;
            await SetSize(size.Width,size.Height);
        }
    }

    static async Task StressCoveragePreview(PreviousBatch[] inputs)
    {
        const int total=175_000,observations=300_000;
        const string preview="多批复核 · 记录预检",busy="预检批次记录";
        var limit=TimeSpan.FromSeconds(120);
        Task<BatchCoverage?> Start()=>w.ReviewBatches(inputs,
            _=>throw new InvalidOperationException("No picker in stress test."),
            ()=>throw new InvalidOperationException("No report in stress test."));
        var abort=Start();
        await Dialog("多批复核");
        Action("预检记录");
        await Dialog(busy);
        await Until(()=>w.ModalTitle.Text!=busy ||
            Rendered<TextBlock>(w.ModalContent).Any(t=>t.Text.StartsWith("读取第 ",StringComparison.Ordinal)),
            "preview progress reached dispatcher",30000);
        Need(w.ModalTitle.Text==busy,"cancel while reading journals");
        var timer=Stopwatch.StartNew();
        Action("取消");
        Need(await abort.WaitAsync(limit)==null && !w.Veil.IsVisible && w.Reader==null,
            "cancelled preflight did not create a stale panel");
        Console.WriteLine($"CANCEL  preview request to dismiss {timer.ElapsedMilliseconds} ms");

        var job=Start();
        await Dialog("多批复核");
        timer.Restart();
        long previous=0,longest=0;
        void Tick()
        {
            long now=timer.ElapsedMilliseconds;
            longest=Math.Max(longest,now-previous);
            previous=now;
        }
        var pulse=new DispatcherTimer(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(16)};
        pulse.Tick+=(_,_)=>Tick();
        pulse.Start();
        try
        {
            Action("预检记录");
            await Dialog(preview,(int)limit.TotalMilliseconds);
            var panel=(CoveragePanel)w.ModalWorkspace.Content;
            var list=panel.Entries;
            var report=panel.Current!;
            async Task Settled(int visible)
            {
                await panel.PendingFilter.WaitAsync(limit);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                w.UpdateLayout();
                Tick();
                string count=$"{visible:N0} / {total:N0} 项";
                Need(panel.Current==report && report.State==ReviewState.Preview && list.Items.Count==visible &&
                    panel.Count.Text==count && panel.Count.ToolTip as string==count &&
                    panel.Empty.IsVisible==(visible==0) && panel.Scope.Text.Contains($"{total:N0} 个文件") &&
                    panel.Hint.Text.Contains("6 批") && panel.Status.Text.Contains("未读取副本正文"),
                    "filter count and unchanged preview denominator "+count);
            }
            await Settled(total);
            Need(report is {Baseline:null,HasWarnings:false,AllListedCovered:false,
                Totals:{Count:total,Pending:total,PendingChecks:observations,FirstReads:0,SecondReads:0,Rechecked:0,
                    Covered:0,MissingChecks:0,Conflicts:0,CandidateBytes:1228800000}} &&
                report.Batches.Count==6 && report.Batches.All(b=>b.Pinned && b.OriginalComplete && b.Recorded==50000),
                "complete synthetic journals, zero payload evidence");
            Need(VirtualizingPanel.GetIsVirtualizing(list) &&
                VirtualizingPanel.GetVirtualizationMode(list)==VirtualizationMode.Recycling,"recycling enabled");
            Console.WriteLine($"PREVIEW  {observations} observations, {total} paths, {previous} ms");
            async Task Locate(int index,int file)
            {
                long begin=timer.ElapsedMilliseconds;
                list.SelectedIndex=index;
                list.ScrollIntoView(list.Items[index]);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                w.UpdateLayout();
                var row=list.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem;
                int opposite=index==0?list.Items.Count-1:0;
                int realized=Rendered<ListBoxItem>(list).Count();
                string name=$"image-{file:D6}.jpg";
                Need(row is {IsSelected:true,IsVisible:true,Content:CoveragePanel.Line line} && line.Title==name &&
                    line.Label=="待复核" && line.Item.Source=="/DCIM/"+name && line.Item.ObjectId==(ulong)(1000+file) &&
                    line.Item.ChosenBatch==null && panel.Selected==line.Item && panel.Inspect.IsEnabled &&
                    Rendered<TextBlock>(row).Any(t=>t.Text==name && t.IsVisible) &&
                    realized is >0 and <256 && list.ItemContainerGenerator.ContainerFromIndex(opposite)==null,
                    "correct realized row and recycled opposite end "+name);
                Rect box=row!.TransformToAncestor(list).TransformBounds(new Rect(row.RenderSize));
                box.Intersect(new Rect(list.RenderSize));
                Need(box.Height>=48 && box.Width>100,"visible row after seek "+name);
                Tick();
                Console.WriteLine($"SEEK  index={index} file={file} rows={realized} visibleHeight={box.Height:F1} ms={previous-begin}");
            }
            async Task Layout(int width,int height)
            {
                await SetSize(width,height);
                await Settled(total);
                foreach(var v in new FrameworkElement[]{panel.Scope,panel.Status,panel.Hint,panel.Filter,panel.BatchButton,
                    panel.Count,panel.QueryBox,panel.Inspect,panel.Header,list,w.Dismiss,w.ModalButtons})
                {
                    var b=v.TransformToAncestor(w.LayoutRoot).TransformBounds(new Rect(v.RenderSize));
                    Need(v.IsVisible && b.Left>=-1 && b.Top>=-1 && b.Right<=w.LayoutRoot.ActualWidth+1 &&
                        b.Bottom<=w.LayoutRoot.ActualHeight+1 && b.Height>10 && b.Width>15,"layout "+v.Name);
                }
                var t=panel.Count;
                var text=new FormattedText(t.Text,CultureInfo.CurrentCulture,t.FlowDirection,
                    new Typeface(t.FontFamily,t.FontStyle,t.FontWeight,t.FontStretch),t.FontSize,t.Foreground,
                    VisualTreeHelper.GetDpi(t).PixelsPerDip);
                bool narrow=text.Width>t.ActualWidth+1;
                Console.WriteLine($"LAYOUT  {width}x{height} list={list.ActualHeight:F1} countText={text.Width:F1} "+
                    $"available={t.ActualWidth:F1} mayTrim={narrow} fullTooltip={t.ToolTip as string==t.Text}");
                await Locate(0,0);
                await Locate(total-1,total-1);
            }

            await Layout(1190,786);
            w.MinWidth=760;w.MinHeight=480;
            await Layout(760,480);
            long start=timer.ElapsedMilliseconds;
            panel.Filter.SelectedIndex=11;
            await Settled(125000);
            Console.WriteLine($"FILTER  repeat candidates 125000 / {total} in {previous-start} ms");
            await Locate(0,25000);
            await Locate(124999,149999);

            start=timer.ElapsedMilliseconds;
            panel.Filter.SelectedIndex=13;
            List<Task> pending=[panel.PendingFilter];
            for(int i=0;i<20;i++)
            {
                panel.Query.Text=$"image-{i:D6}";
                pending.Add(panel.PendingFilter);
            }
            panel.Query.Text="IMAGE-174999.JPG";
            pending.Add(panel.PendingFilter);
            await Task.WhenAll(pending).WaitAsync(limit);
            await Settled(1);
            Need(((CoveragePanel.Line)list.Items[0]).Title=="image-174999.jpg","latest query wins");
            Console.WriteLine($"SEARCH  category and 21 rapid queries in {previous-start} ms");
            panel.Filter.SelectedIndex=11;
            await Settled(0);
            Need(!panel.Inspect.IsEnabled,"empty filter cannot show stale details");
            panel.Query.Clear();
            panel.Filter.SelectedIndex=2;
            await Settled(total);
            panel.Filter.SelectedIndex=1;
            await Settled(0);

            panel.Filter.SelectedIndex=0;
            var prior=panel.PendingFilter;
            panel.Query.Text="image-";
            var last=panel.PendingFilter;
            Need(!last.IsCompleted,"search outstanding when dismissed");
            start=timer.ElapsedMilliseconds;
            Action("关闭");
            Need(await job.WaitAsync(limit)==report,"return preview only");
            await Task.WhenAll(prior,last).WaitAsync(limit);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(panel.Current==null && list.Items.Count==0 && !w.Veil.IsVisible && w.Reader==null &&
                report.Totals.FirstReads==0 && report.State==ReviewState.Preview,"release cancels outstanding results");
            Tick();
            Console.WriteLine($"PASS  coverage stress, close + drain {previous-start} ms, max dispatcher gap {longest} ms. "+
                "Hidden WPF preview only. No payload verification or report.");
        }
        finally{pulse.Stop();}
    }
}

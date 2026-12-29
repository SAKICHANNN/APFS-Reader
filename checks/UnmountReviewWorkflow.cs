using Apfs.Desktop;
using System.Windows.Automation;
using System.Windows.Controls;
using Drive=Apfs.Desktop.MainWindow.StopDrive;
using Snapshot=Apfs.Desktop.MainWindow.StopSnapshot;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Run in the test window without opening a source or obtaining drive letters.
    // Sampling substitutes immutable observations only. Dialogs and decisions
    // are the same ones used by the attached-volume path.
    static async Task UnmountReviewWorkflow()
    {
        const string advice="请先结束复制，关闭打开的文件。";
        const string changed="卸载前状态已变化";
        static TextBlock Line(string id)=>Rendered<TextBlock>(w.ModalContent)
            .Single(t=>AutomationProperties.GetAutomationId(t)==id);
        static bool ExplainsCounts()=>Rendered<TextBlock>(w.ModalContent)
            .Any(t=>t.Text.Contains("文件数") && t.Text.Contains("不能证明复制完成"));
        static void Buttons(params string[] names)
        {
            var buttons=w.ModalButtons.Children.OfType<Button>().ToArray();
            Need(buttons.Select(b=>b.Content?.ToString()).SequenceEqual(names),"preserve selected operation");
            if(names.Length>1 && w.ModalTitle.Text==changed)
                Need(buttons[0].Style==w.FindResource("Primary"),"return is the safe choice");
        }
        Drive idle=new('Q',3,0,0,new(0,0,TimeSpan.FromSeconds(30)));
        Drive current=idle with {Denied=7};
        Drive other=new('R',23,0,2,new(1,2,TimeSpan.FromMilliseconds(400)));
        Snapshot pair=new(current,other);
        Snapshot? now=new(idle);
        int samples=0;
        Snapshot? Sample(){samples++;return now;}
        var limit=TimeSpan.FromSeconds(5);
        var job=w.ReviewUnmount(Sample,false,advice);
        await Dialog("卸载 Q:");
        Buttons("返回","卸载");
        Need(samples==1 && !ExplainsCounts(),"no invented incidents during idle use");
        Action("卸载");
        Need((await job.WaitAsync(limit))?.Action=="unmount" && samples==2,"resample ordinary confirmation");

        int beforeFolders=samples;
        var folder=idle with {Letter=null,Owner=new Apfs.Mount.MountCounters(),Denied=2};
        now=new(folder);
        job=w.ReviewUnmount(Sample,false,advice);
        await Dialog("卸载 临时文件夹");
        Need(Line("StopCountsFolder").Text.Contains("只读文件夹") && ExplainsCounts() &&
            Rendered<TextBlock>(w.ModalContent).Any(t=>t.Text.Contains("临时文件夹会消失")),"folder prompt");
        now=new(folder with {Owner=new Apfs.Mount.MountCounters()});
        Action("卸载");
        Need(await job.WaitAsync(limit)==null,"a replacement folder never inherits consent");
        now=new(folder);
        job=w.ReviewUnmount(Sample,false,advice);
        await Dialog("卸载 临时文件夹");
        now=new(folder with {Reads=8,Activity=new(1,1,TimeSpan.Zero)});
        Action("卸载");
        await Dialog(changed);
        Need(Line("ActiveAtStopFolder").Text.Contains("处理中 1 次"),"folder reads require a second decision");
        Action("返回");
        Need(await job.WaitAsync(limit)==null,"keep the temporary folder open");
        var priorFolder=new Snapshot(folder);
        await w.ShowUnmountResult(priorFolder,priorFolder,priorFolder,true);
        Need(w.ToastText.Text.Contains("临时文件夹已断开") && !w.ToastText.Text.Contains("盘符"),"folder summary");
        var late=w.ShowUnmountResult(priorFolder,priorFolder,new(folder with {Errors=1}),false);
        await Dialog("临时文件夹已断开");
        Need(Line("StopResultFolder").Text.Contains("异常 1 次"),"folder errors after approval");
        Action("知道了");
        await late.WaitAsync(limit);

        int afterFolders=samples;
        Need(afterFolders-beforeFolders==4,"each folder decision sampled twice");
        now=pair;
        job=w.ReviewUnmount(Sample,false,advice);
        await Dialog("卸载 Q: 和 R:");
        string left=Line("StopCountsQ").Text,right=Line("StopCountsR").Text;
        Need(left.Contains("当前版") && left.Contains("拒读 7 次") && left.Contains("异常 0 次") &&
            right.Contains("对照版") && right.Contains("拒读 0 次") && right.Contains("异常 2 次") &&
            Line("ActiveAtStopR").Text.Contains("处理中 1 次") && ExplainsCounts(),"per-letter incidents and activity");
        await Smallest("unmount-review-pair",w.ModalButtons,w.DialogViewport,w.Dismiss);
        Action("返回");
        Need(await job.WaitAsync(limit)==null && samples==afterFolders+1,"return never accepts");

        // Decay or a falling count of open handles cannot cause a warning loop.
        job=w.ReviewUnmount(Sample,false,advice);
        await Dialog("卸载 Q: 和 R:");
        now=new(current,other with {Activity=idle.Activity});
        Action("卸载");
        Need((await job.WaitAsync(limit))?.Action=="unmount","unchanged incidents need no second approval");

        foreach(var risk in new[]{
            idle with {Denied=1},idle with {Errors=1},
            idle with {Activity=new(1,0,null)},idle with {Activity=new(0,1,null)},
            idle with {Reads=4,Activity=new(0,0,TimeSpan.Zero)}})
        {
            now=new(idle);
            job=w.ReviewUnmount(Sample,false,advice);
            await Dialog("卸载 Q:");
            now=new(risk);
            Action("卸载");
            await Dialog(changed);
            Buttons("返回","仍然卸载");
            Need(!job.IsCompleted && Line("StopCountsQ").Text.Contains("Q:"),"new risk forces a decision");
            Action("返回");
            Need(await job.WaitAsync(limit)==null,"second return preserves mount");
        }

        foreach(bool close in new[]{false,true})
        {
            now=pair;
            job=w.ReviewUnmount(Sample,true,advice);
            await Dialog("卸载 Q: 和 R:");
            Buttons("返回","仅卸载","卸载并关闭来源");
            var second=new Snapshot(current,other with {Denied=1});
            now=second;
            Action(close?"卸载并关闭来源":"仅卸载");
            await Dialog(changed);
            string confirm=close?"仍然卸载并关闭来源":"仍然仅卸载";
            Buttons("返回",confirm);
            Need(Line("StopCountsR").Text.Contains("拒读 1 次") && Line("StopChangeR").Text.Contains("新增拒读 1 次") && ExplainsCounts(),"reference-only new denial");
            now=new(current with {Reads=4},other with {Denied=2});
            Action(confirm);
            var accepted=await job.WaitAsync(limit);
            Need(accepted?.Action==(close?"close":"keep") && accepted.Shown==second,
                "preserve intent and the last actually displayed counts during continuous activity");
        }

        now=pair;
        job=w.ReviewUnmount(Sample,false,advice);
        await Dialog("卸载 Q: 和 R:");
        now=null;
        Action("卸载");
        Need(await job.WaitAsync(limit)==null,"lost mount cannot be confirmed");
        now=new(idle);
        job=w.ReviewUnmount(Sample,false,advice);
        await Dialog("卸载 Q:");
        now=new(current);
        Action("卸载");
        await Dialog(changed);
        now=null;
        Action("仍然卸载");
        Need(await job.WaitAsync(limit)==null,"loss during the second decision cannot be ignored");

        await w.ShowUnmountResult(pair,pair,pair,true);
        Need(!w.Veil.IsVisible && w.ToastText.Text.Contains("拒读 7 次") &&
            w.ToastText.Text.Contains("异常 2 次") && w.ToastText.Text.Contains("复制结果"),
            "unchanged incidents survive in the summary without another modal");
        var before=new Snapshot(current with {Denied=8},other);
        var after=new Snapshot(before.Current,other with {Errors=3,Activity=idle.Activity});
        var result=w.ShowUnmountResult(pair,before,after,true);
        await Dialog("只读盘符已卸载");
        Need(Line("StopResultQ").Text.Contains("拒读 8 次") && Line("StopResultR").Text.Contains("异常 2 次") &&
            Line("StopResultR").Text.Contains("异常 3 次") && ExplainsCounts(),"last counters survive teardown");
        Action("知道了");
        await result.WaitAsync(limit);
        Need(!w.Veil.IsVisible,"synthetic unmount review finished");
        Console.WriteLine("PASS  synthetic unmount review, per-drive incidents, refresh, cancellation and late failures");
    }
}

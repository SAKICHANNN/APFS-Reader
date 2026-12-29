using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Shell;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Export;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task TransferView()
    {
        await w.OpenImageAsync(Path.Combine(AppContext.BaseDirectory,"Demo.apfs"));await w.PendingListing;
        var plan=w.Reader!.Plan([w.Current!.Root]);
        const long MB=1_000_000;
        static CopyProgress Sample(int seconds)=>new("复读源文件",@"\实拍素材\雪原\晴天 01.mov",117,1000,seconds*80*MB,
            3200*MB,117,0,0,seconds*80*MB-1700*MB,500*MB)
            {Stage=CopyStage.Rereading,VerifiedBytes=400*MB};
        var pace=new TransferPace();
        var sample=Sample(24);
        CopyProgress Point(int n)=>Sample(n) with{FileBytes=0,VerifiedBytes=0};
        for(int i=0;i<=22;i++)
        {
            var (s,e)=pace.Update(Point(i),i);
            Need((i>=3)==(s!="") && (i>=20)==(e!=""),"sufficient active time before rates or ETA");
        }
        Need(pace.Update(sample,24)==("80 MB/秒","数据处理还需约 2 分钟"),"three passes count once in remaining estimate");
        Need(pace.Update(sample,32)==("等待新进度",""),"no rate or ETA during a stall");
        Need(pace.Update(Sample(25),35)==("",""),"reset after prolonged stall");
        Need(pace.Update(Sample(26),38).Speed!="" && pace.Update(sample,39)==("",""),"counter regression restarts measurement");
        Need(pace.Update(sample with{Failed=1},41)==("","") &&
            pace.Update(sample with{Skipped=1},42)==("",""),"exceptions suppress rates");
        var panel=new TransferPanel(plan);
        var feed=panel.Feed;
        void Push(CopyProgress p,int t,bool cancelled=false)
        {
            feed.Report(p);
            panel.Refresh(TimeSpan.FromSeconds(t),cancelled);
        }
        Push(sample with{Stage=CopyStage.CheckPreviousBefore,ReviewIndex=4,ReviewCount=10,VerifiedBytes=0,FileBytes=0},0);
        Need(panel.Overall.IsIndeterminate && panel.Amount.Text.Contains("4 / 10") && !panel.Passes.IsVisible,
            "prior check has own denominator");
        for(int i=0;i<=21;i++)Push(Point(i),1+i);
        Push(sample,25);
        Need(panel.Amount.Text.Contains("20") && panel.SourceChip.Background!=panel.CopyChip.Background &&
            panel.Verified.Text.Contains("400 MB") && panel.Speed.Text=="80 MB/秒" &&
            panel.Estimate.Text.EndsWith("2 分钟"),"verified bytes separated from processed work");
        Push(sample with{CheckedBytes=9600*MB,Stage=CopyStage.CheckingTarget},30);
        Need(panel.Overall.IsIndeterminate && panel.Amount.Text=="" && panel.Speed.Text=="" && panel.Estimate.Text=="",
            "last payload cannot claim a sealed result");
        Push(sample with{Stage=CopyStage.CheckPreviousAfter,ReviewIndex=10,ReviewCount=10,FileBytes=0},35);
        Need(panel.StageName.Text.StartsWith("收尾复查") && panel.Overall.IsIndeterminate && panel.Amount.Text.Contains("10 / 10"),
            "final receipt review is independent");
        Push(sample with{Stage=CopyStage.Finalizing},37);
        Need(panel.Overall.IsIndeterminate && panel.Amount.Text=="" && panel.Passes.Visibility==Visibility.Collapsed,
            "sealing never displays percent or rate");
        Push(new CopyProgress("已核对","空文件",1,2,0,0,1,0,0,0,0){Stage=CopyStage.Verified},40);
        Need(!panel.Overall.IsIndeterminate && panel.Overall.Value==0.5 && panel.Speed.Text=="","zero size falls back to items");
        Push(sample,48,true);
        Need(panel.StageName.Text.StartsWith("正在停止") && panel.Speed.Text=="" && panel.Estimate.Text=="","clear timing after cancel");

        panel=new TransferPanel(plan);
        feed=panel.Feed;
        var finish=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run=w.Work("校验复制","",(ct,_)=>
        {
            ct.Register(()=>finish.TrySetResult(true));
            return finish.Task;
        },transfer:panel);
        try
        {
            await Dialog("校验复制");
            await Task.Run(()=>feed.Report(sample));
            await Until(()=>panel.Verified.Text.Contains("400 MB") && w.TaskbarItemInfo.ProgressState==TaskbarItemProgressState.Normal,"UI feed");
            Need(w.TaskbarItemInfo.ProgressValue==0.2 && panel.EntryPath.Text==sample.Path,"current rate stage in taskbar");
            await Snap("transfer");
            await Smallest("transfer",()=>
            {
                var origin=panel.Overall.TranslatePoint(new Point(),w.DialogViewport);
                Need(panel.Overall.IsVisible && panel.Overall.ActualHeight is >=5 and <=7 &&
                    panel.Overall.ActualWidth>=300 && origin.X>=-1 && origin.Y>=0 &&
                    origin.Y+panel.Overall.ActualHeight<=w.DialogViewport.ViewportHeight &&
                    origin.X+panel.Overall.ActualWidth<=w.DialogViewport.ActualWidth+1,
                    "six-DIP progress indicator within visible viewport");
            },panel.Passes,panel.Verified,panel.EntryAmount,w.ModalButtons);
            feed.Report(sample with{Failed=1,Skipped=1,Verified=115,Path=@"\资料\"+new string('长',320)+".mov"});
            await Until(()=>panel.Exceptions.IsVisible,"failure and skip visible");
            await Snap("transfer-skips");
            await Smallest("transfer-skips",panel.Exceptions,w.ModalButtons);
            feed.Report(sample with{Stage=CopyStage.CheckPreviousAfter,ReviewIndex=30,ReviewCount=240,FileBytes=0});
            await Until(()=>panel.StageName.Text.StartsWith("收尾复查"),"old input recheck");
            await Snap("transfer-prior");
            feed.Report(sample with{Stage=CopyStage.Finalizing});
            await Until(()=>panel.StageName.Text.StartsWith("收尾检查"),"receipt stage");
            Need(w.TaskbarItemInfo.ProgressState==TaskbarItemProgressState.Indeterminate,"receipt taskbar");
            await Snap("transfer-finish");
            Action("取消");
            Need(await run && !w.Veil.IsVisible && w.TaskbarItemInfo.ProgressState==TaskbarItemProgressState.None,
                "cancel progress and reset taskbar");
        }
        finally{finish.TrySetResult(true);await run;}
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Click(w.CloseSource);await Until(()=>w.Reader==null,"close transfer source");
        Console.WriteLine("PASS  progress in real work dialog, three passes, throughput, ETA, stall, stale paths, skips, old batches and reset");
    }
}

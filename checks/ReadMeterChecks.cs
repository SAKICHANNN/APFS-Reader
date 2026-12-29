using System.IO;
using Apfs.Core;
using Apfs.Desktop;
using Apfs.Reader;
using static Apfs.Core.PartitionScanStage;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static void ReadMeterChecks()
    {
        const long size=12_000_000_000_000;
        var meter=new PartitionReadMeter(size);
        static ScanProgress Scan(PartitionScanStage stage,long done)=>new("ignored",done,size){PartitionStage=stage};
        PartitionReadMeter.View? Show(PartitionScanStage stage,long done,int second)=>
            meter.Update(Scan(stage,done),TimeSpan.FromSeconds(second));
        Need(Show(FirstRead,0,0) is {Fraction:0} &&
            Show(FirstRead,100_000_000,1) is {} initial && !initial.Message.Contains("/秒"),"warm-up");
        var m=Show(FirstRead,1_000_000_000,10)!;
        Need(m.Fraction is >0 and <0.001 && m.Message.Contains("100 MB/秒") && m.Message.Contains("67 小时"),
            "both passes included in a 12 TB estimate");
        var wait=meter.Update(null,TimeSpan.FromSeconds(22));
        Need(wait!=null && wait.Fraction==m.Fraction && wait.Message.Contains("等待") &&
            !wait.Message.Contains("小时") && !wait.Message.Contains("/秒"),"stale estimate removed");
        Need(!Show(FirstRead,1_100_000_000,23)!.Message.Contains("/秒"),"restart samples after a stall");
        Need(Show(FirstRead,size,120000) is {Fraction:0.5} &&
            Show(ConfirmRead,0,120001) is {Fraction:0.5} second && !second.Message.Contains("/秒"),
            "no reset to zero and no stale first-pass rate");
        Need(Show(FirstRead,size,120002)==null && Show(ConfirmRead,size/2,240000) is {Fraction:0.75} &&
            Show(ConfirmRead,1,240001)==null,"ignore delayed reports without rewinding");
        Need(Show(ConfirmRead,size-1,300000) is {Fraction:<1} nearly && !nearly.Message.Contains("100%"),
            "last byte is still pending");
        Need(Show(ConfirmRead,size,300001) is {Fraction:null} final && final.Message.Contains("最后核对") &&
            final.Message.Contains("保持连接"),"read completion cannot mean saved");
        Need(Show(CheckIndex,0,300002) is {Fraction:null} && Show(SaveIndex,0,300003) is {Fraction:null} save &&
            save.Message.Contains("正在保存") && Show(ConfirmRead,size,300004)==null,"index phases do not reset the bar");
        Need(meter.Update(new("other",0,50),TimeSpan.FromSeconds(300005))==null,"leave other operations alone");
        var reuse=new PartitionReadMeter(size);
        Need(!reuse.Update(Scan(CheckIndex,99),TimeSpan.Zero)!.Message.Contains("已完成两遍"),"not a fresh capture");
        var cap=new PartitionReadMeter(16L<<40);
        var edge=cap.Update(new("untrusted", (16L<<40)-1,16L<<40){PartitionStage=ConfirmRead},TimeSpan.FromDays(12));
        Need(edge is {Fraction:<1 and >0.99999} && edge.Message.Contains("99") && !edge.Message.Contains("100"),
            "bounded 16 TiB totals and percentage");
        Console.WriteLine("PASS  two-pass progress, slow transfer, stale estimates, index publication and last byte");
    }

    static async Task ReadMeterWindow(DeviceWorkspaceDialog d,IProgress<ScanProgress> feed,long size,string run)
    {
        async Task Stage(PartitionScanStage stage,long done,double? ratio,string text)
        {
            feed.Report(new("internal machine label",done,size){PartitionStage=stage});
            await Until(()=>d.Message.Text.Contains(text) && d.Meter.IsIndeterminate==(ratio==null) &&
                (ratio==null || d.Meter.Value==ratio),"progress "+stage);
            Need(d.Running && d.Meter.IsVisible && !d.Fields.IsEnabled && !d.Apply.IsEnabled &&
                d.Request==null && !d.Message.Text.Contains("internal"),"no access while checking");
        }
        await Stage(FirstRead,size/2,0.25,"第 1 遍");
        await Stage(FirstRead,size,0.5,"第 1 遍");
        await Stage(ConfirmRead,0,0.5,"第 2 遍");
        await Stage(ConfirmRead,size/2,0.75,"第 2 遍");
        await CenterSnap(d,Path.Combine(run,"guide-reading"));
        await Stage(ConfirmRead,size,null,"最后核对");
        await Stage(CheckIndex,0,null,"本机辅助文件");
        await Stage(SaveIndex,0,null,"正在保存");
        Need(d.Message.Text.Contains("保持连接") && d.Back.IsEnabled,"save does not offer disconnect");
    }
}

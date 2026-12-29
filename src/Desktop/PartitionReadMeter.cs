using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Desktop;

// This is read progress, never evidence that an index is ready to use.
// The actual operation must finish its identity, publication and exit checks.
internal sealed class PartitionReadMeter(long bytes)
{
    internal sealed record View(string Message,double? Fraction);
    readonly Queue<(TimeSpan Time,long Position)> samples=[];
    PartitionScanStage stage;
    TimeSpan last;
    long done;
    bool readEnded;

    static string Remaining(double seconds)
    {
        if(seconds>=86400)return $"{Math.Ceiling(seconds/3600):N0} 小时";
        int minutes=(int)Math.Ceiling(seconds/60);
        return minutes<60?$"{minutes} 分钟":minutes%60==0?$"{minutes/60} 小时":
            $"{minutes/60} 小时 {minutes%60} 分钟";
    }

    internal View? Update(ScanProgress? report,TimeSpan now)
    {
        if(report!=null)
        {
            if(report.PartitionStage is PartitionScanStage.CheckIndex or PartitionScanStage.SaveIndex)
            {
                readEnded|=stage==PartitionScanStage.ConfirmRead;
                samples.Clear();
                stage=report.PartitionStage;
                // A restore may also report CheckIndex without any device pass.
                return new(stage==PartitionScanStage.SaveIndex?"正在保存并复核本机辅助文件。请保持连接。":
                    readEnded?"已完成两遍读取，正在核对本机辅助文件。请保持连接。":
                    "正在核对本机辅助文件。请保持连接。",null);
            }
            if(report.PartitionStage is not (PartitionScanStage.FirstRead or PartitionScanStage.ConfirmRead) ||
                bytes is <=0 or >16L<<40 || report.Total!=bytes || report.Count<0 || report.Count>bytes)
            {
                samples.Clear();
                stage=PartitionScanStage.None;
                done=0;
                readEnded=false;
                return null;
            }
            bool confirm=report.PartitionStage==PartitionScanStage.ConfirmRead;
            long position=(confirm?bytes:0)+report.Count;
            // Delayed messages cannot rewind the bar or revive an old estimate.
            if(stage is PartitionScanStage.CheckIndex or PartitionScanStage.SaveIndex ||
                stage==PartitionScanStage.ConfirmRead && !confirm || position<done || now<last)return null;
            if(stage!=report.PartitionStage || now-last>=TimeSpan.FromSeconds(12))samples.Clear();
            if(position!=done || stage!=report.PartitionStage)
            {
                done=position;last=now;
                samples.Enqueue((now,done));
                while(samples.Count>192 || now-samples.Peek().Time>TimeSpan.FromSeconds(45))samples.Dequeue();
            }
            stage=report.PartitionStage;
        }
        if(stage is not (PartitionScanStage.FirstRead or PartitionScanStage.ConfirmRead))return null;
        long total=2*bytes;
        if(done==total)return new("两遍读取已结束，正在做最后核对。请保持连接。",null);
        bool stalled=now-last>=TimeSpan.FromSeconds(12);
        if(report==null && !stalled)return null;
        string pass=stage==PartitionScanStage.FirstRead?"第 1 遍读取":"第 2 遍核对";
        // Truncate instead of rounding the last few bytes up to completion.
        string status=$"{pass}  ·  总读取进度 {done*1000/total/10m:0.0}%";
        if(stalled)return new(status+"。正在等待硬盘响应，请勿拔线。",(double)done/total);
        if(samples.TryPeek(out var first) && (last-first.Time).TotalSeconds is >=5 and var span &&
            done-first.Position>=32L<<20)
        {
            double rate=(done-first.Position)/span;
            double left=(total-done)/rate;
            status+=$"  ·  {Display.Size((long)rate)}/秒，"+(left<60?"预计不到 1 分钟读完":"预计还要读 "+Remaining(left));
        }
        return new(status+"。请保持连接。",(double)done/total);
    }
}

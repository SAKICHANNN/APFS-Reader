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
        if(seconds>=86400)return VolumeText.HoursLeft(Math.Ceiling(seconds/3600));
        int minutes=(int)Math.Ceiling(seconds/60);
        return minutes<60?VolumeText.MinutesLeft(minutes):minutes%60==0?VolumeText.HoursLeft(minutes/60):
            VolumeText.TimeLeft(minutes/60,minutes%60);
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
                return new(stage==PartitionScanStage.SaveIndex?VolumeText.SavingIndex:
                    readEnded?VolumeText.ValidatingIndex:
                    VolumeText.CheckingIndex,null);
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
        if(done==total)return new(VolumeText.FinalCheck,null);
        bool stalled=now-last>=TimeSpan.FromSeconds(12);
        if(report==null && !stalled)return null;
        string pass=stage==PartitionScanStage.FirstRead?VolumeText.FirstRead:VolumeText.Compare;
        // Truncate instead of rounding the last few bytes up to completion.
        string status=VolumeText.TotalProgress(pass,done*1000/total/10m);
        if(stalled)return new(status+VolumeText.Stalled,(double)done/total);
        if(samples.TryPeek(out var first) && (last-first.Time).TotalSeconds is >=5 and var span &&
            done-first.Position>=32L<<20)
        {
            double rate=(done-first.Position)/span;
            double left=(total-done)/rate;
            status+=VolumeText.Rate(Display.Size((long)rate))+(left<60?VolumeText.LessMinute:VolumeText.Estimated+Remaining(left));
        }
        return new(status+VolumeText.KeepConnected,(double)done/total);
    }
}

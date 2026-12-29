using System.Globalization;
using System.Threading.Channels;
using Apfs.Core;

namespace Apfs.Reader;

/// <summary>Each percentage is local to one pass. Only a returned DriveStatus means the drive is ready.</summary>
public enum NativePreparationStep
{
    WritingStarter,ReadingStarter,CheckingSource,CheckingLayout,
    RecheckingLayout,CheckingWorkspace,WritingImage,ReadingImage,ComparingImage,
    CheckingEdits,RecheckingEdits,CheckingPartitionIndex
}

public static partial class NativeVolumes
{
    // Keep the existing text callback wire-compatible. Never forward a
    // filename, label, arbitrary worker text or receipt as a percentage.
    static readonly (NativePreparationStep Step,string Text)[] passes=
    [
        (NativePreparationStep.WritingStarter,"写入空白底本"),
        (NativePreparationStep.ReadingStarter,"回读空白底本并核对 SHA-256"),
        (NativePreparationStep.CheckingSource,"核对来源镜像"),
        (NativePreparationStep.CheckingLayout,"核对空白卷布局"),
        (NativePreparationStep.RecheckingLayout,"再次核对空白卷布局"),
        (NativePreparationStep.CheckingWorkspace,"核对工作区来源"),
        (NativePreparationStep.WritingImage,"写入独立的新镜像"),
        (NativePreparationStep.ReadingImage,"回读新镜像并核对 SHA-256"),
        (NativePreparationStep.ComparingImage,"比对新镜像与来源"),
        (NativePreparationStep.CheckingEdits,"读取本机改动"),
        (NativePreparationStep.RecheckingEdits,"再次读取本机改动"),
        (NativePreparationStep.CheckingPartitionIndex,"读取分区索引")
    ];

    static string Text(NativePreparationStep step,int percent)=>
        FormattableString.Invariant($"正在{passes[(int)step].Text}  ·  {percent}%");

    /// <summary>Recognizes only the canonical, phase-specific progress messages for one preparation pass.</summary>
    public static bool TryReadPreparation(string? message,out NativePreparationStep step,out int percent)
    {
        step=default;
        percent=0;
        if(message is not {Length:>5 and <=64} || message[^1]!='%')return false;
        int start=message.LastIndexOf(' ')+1;
        if(start==0 || message.Length-start is <2 or >4 ||
            !int.TryParse(message.AsSpan(start,message.Length-start-1),NumberStyles.None,
                CultureInfo.InvariantCulture,out int value) || value is <0 or >100)return false;
        foreach(var pass in passes)
        {
            if(message!=Text(pass.Step,value))continue;
            step=pass.Step;
            percent=value;
            return true;
        }
        return false;
    }

    internal sealed class PreparationMeter(Action<string> emit)
    {
        NativePreparationStep? previous;
        int sent;
        long reported;

        internal void Report(NativePreparationStep step,long count,long total)
        {
            if(total<=0 || count<0 || count>total)return;
            int percent=(int)(100m*count/total);
            long now=Environment.TickCount64;
            if(previous==step && (percent<=sent || percent<100 && now-reported<500))return;
            previous=step;
            sent=percent;
            reported=now;
            emit(Text(step,percent));
        }

        internal Action<long,long> Track(NativePreparationStep step)=>(done,total)=>Report(step,done,total);
        internal IProgress<ScanProgress> Source(bool workspace)=>new Pass(this,workspace?
            NativePreparationStep.CheckingWorkspace:NativePreparationStep.CheckingSource,"读取镜像文件",true);
        internal IProgress<ScanProgress> Journal(bool again)=>new Pass(this,again?
            NativePreparationStep.RecheckingEdits:NativePreparationStep.CheckingEdits,
            WorkspaceReceipt.ProgressLabel,false);
        internal IProgress<ScanProgress> DeviceIndex()=>new Pass(this,NativePreparationStep.CheckingPartitionIndex,
            VerifiedSlice.IndexProgress,false,PartitionScanStage.CheckIndex);
        internal IProgress<ScanProgress> Readback()=>new Pass(this,
            NativePreparationStep.ReadingImage,"回读新镜像并核对 SHA-256",false);

        sealed class Pass(PreparationMeter owner,NativePreparationStep step,string label,bool fraction,
            PartitionScanStage partition=PartitionScanStage.None)
            :IProgress<ScanProgress>
        {
            public void Report(ScanProgress value)
            {
                if(value.Step==label && value.Total is long total && value.PercentOnly==fraction &&
                    value.PartitionStage==partition)
                    owner.Report(step,value.Count,total);
            }
        }
    }

    internal sealed class SeedProgress(IProgress<string> sink):IProgress<ScanProgress>
    {
        readonly PreparationMeter meter=new(sink.Report);
        public void Report(ScanProgress value)
        {
            if(value.PercentOnly || value.Total is not long total)return;
            if(value.Step=="写入新镜像")meter.Report(NativePreparationStep.WritingStarter,value.Count,total);
            if(value.Step=="回读新镜像并核对 SHA-256")meter.Report(NativePreparationStep.ReadingStarter,value.Count,total);
        }
    }

    // The producer may be inside the session or stage lock. It never
    // calls a pipe writer there. The single consumer finishes before any
    // subsequent message, including the commit handshake, can be sent.
    internal static async Task DuringPreparation(Func<string,Task> report,CancellationToken cancel,
        Action<PreparationMeter,CancellationToken> prepare)
    {
        cancel.ThrowIfCancellationRequested();
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var queue=Channel.CreateBounded<string>(new BoundedChannelOptions(32)
        {
            SingleReader=true,SingleWriter=true,FullMode=BoundedChannelFullMode.DropOldest
        });
        var producer=Task.Run(()=>
        {
            try
            {
                lifetime.Token.ThrowIfCancellationRequested();
                prepare(new(text=>queue.Writer.TryWrite(text)),lifetime.Token);
            }
            finally{queue.Writer.TryComplete();}
        });
        try
        {
            await foreach(string message in queue.Reader.ReadAllAsync(cancel).ConfigureAwait(false))
            {
                cancel.ThrowIfCancellationRequested();
                await report(message).ConfigureAwait(false);
            }
        }
        catch
        {
            lifetime.Cancel();
            try{await producer.ConfigureAwait(false);}catch(Exception){ }
            throw;
        }
        await producer.ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
    }
}

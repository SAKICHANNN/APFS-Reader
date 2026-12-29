using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class DeviceWorkspaceDialog
{
    sealed record Plan(DeviceVolume Volume,DeviceRecoveryRequest Source,WorkspaceRecoveryResult Result);
    Plan? preview;
    bool completed;
    sealed record ChoiceAtStart(long Revision,Mode Action,DeviceVolume Volume,DeviceRecoveryRequest Files);
    sealed record Report(ChoiceAtStart Start,string Digest,string? File);
    Report? displayed;

    ChoiceAtStart SelectionAtStart(DeviceVolume volume)=>new(editVersion,Operation,volume,Recovery(volume));

    bool Matches(ChoiceAtStart start)=>!closed && !guided && Selected==start.Volume &&
        start==SelectionAtStart(start.Volume);

    static bool Digest(string? value)=>value is {Length:64} && value.All(char.IsAsciiHexDigit) &&
        !value.All(c=>c=='0');

    bool VerifiedIndex(PartitionIndexReceipt r,DeviceVolume volume)=>
        r.VolumeId==volume.VolumeId && r.ContainerId==volume.ContainerId && r.VolumeXid==volume.VolumeXid &&
        r.Checkpoint==volume.Checkpoint && r.PartitionBytes==device.Size && r.IndexBytes==ops.IndexBytes &&
        Digest(r.PartitionSha256) && Digest(r.IndexSha256) && Digest(r.BindingSha256);

    // Consistency of the fields shown before consent. The worker still
    // authenticates the journal, commit chain, catalog and copied bytes.
    static bool PossiblePreview(WorkspaceRecoveryResult r)
    {
        const int page=4096;
        if(!Digest(r.SourceId) || !Digest(r.SourceSha256) || !Digest(r.TargetSha256) ||
            r.TargetBytes<page || r.SourceBytes<r.TargetBytes || r.TargetBytes%page!=0 ||
            r.RecoveredTailBytes!=r.SourceBytes-r.TargetBytes ||
            (r.RecoveredTailBytes==0)!=r.SourceSha256.Equals(r.TargetSha256,StringComparison.OrdinalIgnoreCase) ||
            r.Blocks<0 || r.PayloadBytes<r.Blocks || r.PayloadBytes>65536L*r.Blocks)return false;
        if(r.Generation==0)return r.SourceBytes==page && r.Blocks==0;
        // Each save needs at least a metadata page and a seal, after the header.
        return r.Generation>0 && r.Generation<=(r.TargetBytes/page-1)/2;
    }

    void ResetResult()
    {
        preview=null;
        displayed=null;
        Use.Visibility=Visibility.Collapsed;
        completed=false;
        Outcome.Visibility=Visibility.Collapsed;
        Receipt.Clear();
        Copy.Content=SetupText.CopyDigest;
    }

    void Result(ChoiceAtStart start,string title,string details,string sha,string? file=null)
    {
        // Publication can win a race with cancellation. Preserve the receipt
        // under the original volume, even if it cannot be used in this form.
        if(file!=null)
        {
            var v=start.Volume;
            remember(new(start.Action==Mode.Index?SetupText.PartitionIndex:SetupText.RecoveryCopy,
                Path.GetFileName(file),v.VolumeId,v.Checkpoint,sha));
        }
        if(!Matches(start))throw new IOException(file==null?SetupText.RefreshPreview:SetupText.SavedElsewhere);
        completed=file!=null;
        displayed=new(start,sha,file);
        SummaryTitle.Text=title;
        Summary.Text=details;
        Receipt.Text=sha;
        Use.Visibility=completed?Visibility.Visible:Visibility.Collapsed;
        Use.Content=Operation==Mode.Index?SetupText.UseIndex:SetupText.UseRecovered;
        Copy.Content=SetupText.CopyDigest;
        Outcome.Visibility=Visibility.Visible;
        _=Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>
        {
            if(!closed && Outcome.IsVisible)Outcome.BringIntoView();
        }));
    }

    void CopyClick(object sender,RoutedEventArgs e)
    {
        if(Running || !Outcome.IsVisible || displayed is not {} r || Receipt.Text!=r.Digest || !Matches(r.Start))return;
        try{Clipboard.SetText(r.Digest);Copy.Content=SetupText.Copied;}
        catch(System.Runtime.InteropServices.ExternalException){Copy.Content=SetupText.CopyAgain;}
    }

    void UseClick(object sender,RoutedEventArgs e)
    {
        if(Running || !completed || displayed is not {File:{} file} r ||
            Receipt.Text!=r.Digest || !Matches(r.Start))return;
        string digest=r.Digest;
        Change(()=>
        {
            if(Operation==Mode.Index)
            {
                ActionMode.SelectedIndex=(int)Mode.Create;
                IndexFile.Text=file;
                IndexDigest.Text=digest;
                LogFile.Clear();
                LogDigest.Clear();
            }
            else
            {
                ActionMode.SelectedIndex=(int)Mode.Reopen;
                LogFile.Text=file;
                LogDigest.Text=digest;
            }
            Destination.Clear();
        });
        LogFile.Focus();
        LogFile.BringIntoView();
    }

    async void ReadClick(object sender,RoutedEventArgs e)
    {
        if(Running || closed)return;
        Change(()=>
        {
            SetVolumes([]);
            IndexFile.Clear();IndexDigest.Clear();LogFile.Clear();LogDigest.Clear();Destination.Clear();
        });
        await Run(async (cancel,progress)=>
        {
            var values=await ops.Volumes(cancel,progress);
            cancel.ThrowIfCancellationRequested();
            if(values.Count==0)throw new IOException(SetupText.NoVolumes);
            SetVolumes(values);
        });
    }

    async void ApplyClick(object sender,RoutedEventArgs e)
    {
        if(Running || closed || reviewing!=null || completed || !Apply.IsEnabled || Selected is not {} volume)return;
        try
        {
            if(guided){await ApplyGuide(volume);return;}
            if(!CanProceed() || Acknowledge.Visibility==Visibility.Visible && Acknowledge.IsChecked!=true)return;
            if(Operation is Mode.Create or Mode.Reopen)
            {
                Request=Attachment(volume);
                DialogResult=true;
                return;
            }
            var start=SelectionAtStart(volume);
            if(Operation==Mode.Index)
            {
                string path=start.Files.PartitionIndex;
                await Run(async (cancel,progress)=>
                {
                    var r=await ops.Capture(volume,path,cancel,progress);
                    if(!VerifiedIndex(r,volume))throw new IOException(SetupText.BadIndexReceipt);
                    Result(start,SetupText.IndexSaved,SetupText.IndexMatch,r.IndexSha256,path);
                });
                return;
            }
            var source=start.Files;
            var pending=preview;
            if(pending==null)
            {
                await Run(async (cancel,progress)=>
                {
                    var result=await ops.Preview(source,volume,cancel,progress);
                    cancel.ThrowIfCancellationRequested();
                    if(!PossiblePreview(result))throw new IOException(SetupText.InvalidPreview);
                    Result(start,SetupText.PreviewReady,SetupText.RecoverySummary(result,false),result.SourceSha256);
                    preview=new(volume,source,result);
                });
                return;
            }
            if(pending.Volume!=volume || pending.Source!=source || pending.Result.Generation<1 ||
                displayed?.Start!=start || Receipt.Text!=pending.Result.SourceSha256 || source.Destination==null)
                throw new IOException(SetupText.RecoveryChanged);
            var request=source with{ExpectedWorkspace=pending.Result.SourceSha256};
            await Run(async (cancel,progress)=>
            {
                var copy=await ops.Recover(request,volume,cancel,progress);
                if(copy!=pending.Result)throw new IOException(SetupText.BadRecoveryReceipt);
                Result(start,SetupText.SavedRecovery,SetupText.RecoverySummary(copy,true),
                    copy.TargetSha256,source.Destination);
            });
        }
        catch(Exception error)
        {
            Request=null;
            Say(Display.Error(error),true);
        }
    }

    sealed class Feed:IProgress<ScanProgress>
    {
        ScanProgress? latest;
        public void Report(ScanProgress progress)=>Interlocked.Exchange(ref latest,progress);
        internal ScanProgress? Take()=>Interlocked.Exchange(ref latest,null);
    }

    async Task Run(Func<CancellationToken,IProgress<ScanProgress>,Task> work,bool receiptOnly=false)
    {
        if(Running || closed)return;
        using var owner=new CancellationTokenSource();
        busy=owner;
        ResetResult();
        Acknowledge.IsChecked=false;
        Fields.IsEnabled=Apply.IsEnabled=false;
        Back.Content=SetupText.CancelOperation;
        Meter.Visibility=Visibility.Visible;
        Meter.IsIndeterminate=true;
        Say(receiptOnly?SetupText.ReadingDevice:SetupText.AccessHint);
        var feed=new Feed();
        var read=new PartitionReadMeter(device.Size);
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        var timer=new DispatcherTimer(DispatcherPriority.Background,Dispatcher){Interval=TimeSpan.FromMilliseconds(180)};
        timer.Tick+=(_,_)=>
        {
            if(owner!=busy || owner.IsCancellationRequested)return;
            var p=feed.Take();
            if(read.Update(p,elapsed.Elapsed) is {} status)
            {
                Meter.IsIndeterminate=status.Fraction==null;
                if(status.Fraction is {} fraction)Meter.Value=fraction;
                if(Message.Text!=status.Message)Say(status.Message);
                return;
            }
            if(p==null || p.PartitionStage!=PartitionScanStage.None)return;
            Meter.IsIndeterminate=p.Total is null or <=0;
            if(!Meter.IsIndeterminate)Meter.Value=Math.Clamp((double)p.Count/p.Total!.Value,0,1);
            Say(p.Step+(Meter.IsIndeterminate?"":p.PercentOnly?$"   {Meter.Value:P1}":
                $"   {p.Count:N0} / {p.Total:N0}   {Meter.Value:P1}"));
        };
        timer.Start();
        string? issue=null;
        bool canceled=false;
        try{await work(owner.Token,feed);}
        catch(OperationCanceledException)
        {
            canceled=true;
            issue=receiptOnly?SetupText.ReadCanceled:SetupText.PartialCanceled;
        }
        catch(Exception error){issue=Display.Error(error);}
        finally
        {
            timer.Stop();
            busy=null;
            Fields.IsEnabled=Back.IsEnabled=true;
            Back.Content=SetupText.Close;
            Meter.Visibility=Visibility.Collapsed;
            Refresh();
            if(issue!=null)Say(issue,true);
            else if(owner.IsCancellationRequested && completed)
                Say(SetupText.SavedDespiteCancel);
            // Never close over a device warning or a just-published digest.
            if(closeAfter && prepared==null && (canceled || issue==null && !completed))_=Dispatcher.BeginInvoke(Close);
            closeAfter=false;
        }
    }

    void Stop()
    {
        if(busy==null || busy.IsCancellationRequested)return;
        Back.IsEnabled=false;
        Say(SetupText.Stopping);
        busy.Cancel();
    }

    void ClosingDialog(object? sender,CancelEventArgs e)
    {
        if(reviewing is {} history)
        {
            e.Cancel=true;
            history.Close();
            return;
        }
        if(!Running)return;
        e.Cancel=true;
        closeAfter=true;
        Stop();
    }

    void BackClick(object sender,RoutedEventArgs e)
    {
        if(Running)Stop();
        else Close();
    }

    void Shortcuts(object sender,KeyEventArgs e)
    {
        if(e.Key!=Key.Escape || Volumes.IsDropDownOpen || ActionMode.IsDropDownOpen)return;
        e.Handled=true;
        BackClick(this,e);
    }
}

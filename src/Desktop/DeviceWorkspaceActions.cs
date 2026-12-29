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
    string? published;

    void ResetResult()
    {
        preview=null;
        published=null;
        completed=false;
        Outcome.Visibility=Visibility.Collapsed;
        Receipt.Clear();
        Copy.Content="复制摘要";
    }

    void Result(string title,string details,string sha,string? file=null)
    {
        completed=file!=null;
        published=file;
        SummaryTitle.Text=title;
        Summary.Text=details;
        Receipt.Text=sha;
        Use.Visibility=completed?Visibility.Visible:Visibility.Collapsed;
        Use.Content=Operation==Mode.Index?"用这个索引新建工作区":"用恢复副本继续编辑";
        Copy.Content="复制摘要";
        Outcome.Visibility=Visibility.Visible;
        if(file!=null)
        {
            var v=Selected!;
            remember(new(Operation==Mode.Index?"分区索引":"恢复副本",
                Path.GetFileName(file),v.VolumeId,v.Checkpoint,sha));
        }
        _=Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(()=>
        {
            if(!closed && Outcome.IsVisible)Outcome.BringIntoView();
        }));
    }

    void CopyClick(object sender,RoutedEventArgs e)
    {
        if(Running || !Outcome.IsVisible || Receipt.Text.Length!=64)return;
        try{Clipboard.SetText(Receipt.Text);Copy.Content="已复制";}
        catch(System.Runtime.InteropServices.ExternalException){Copy.Content="重试复制";}
    }

    void UseClick(object sender,RoutedEventArgs e)
    {
        if(Running || !completed || published==null || Selected==null || Receipt.Text.Length!=64)return;
        string file=published,digest=Receipt.Text;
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
            if(values.Count==0)throw new IOException("该分区没有可选的当前卷。");
            SetVolumes(values);
        });
    }

    async void ApplyClick(object sender,RoutedEventArgs e)
    {
        if(Running || closed || completed || !Apply.IsEnabled || Selected is not {} volume)return;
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
            if(Operation==Mode.Index)
            {
                string path=IndexFile.Text;
                await Run(async (cancel,progress)=>
                {
                    var r=await ops.Capture(volume,path,cancel,progress);
                    if(r.VolumeId!=volume.VolumeId || r.ContainerId!=volume.ContainerId ||
                        r.VolumeXid!=volume.VolumeXid || r.Checkpoint!=volume.Checkpoint ||
                        r.PartitionBytes!=device.Size || r.IndexBytes!=ops.IndexBytes ||
                        r.IndexSha256.Length!=64 || !r.IndexSha256.All(char.IsAsciiHexDigit))
                        throw new IOException("索引回执与所选卷不符。请勿使用本次结果。");
                    Result("已保存分区索引","两遍读取一致。请另行保管下面的索引 SHA-256。索引不能代替备份。",
                        r.IndexSha256,path);
                });
                return;
            }
            var source=Recovery(volume);
            var pending=preview;
            if(pending==null)
            {
                await Run(async (cancel,progress)=>
                {
                    var result=await ops.Preview(source,volume,cancel,progress);
                    cancel.ThrowIfCancellationRequested();
                    preview=new(volume,source,result);
                    Result("只读预览完成，尚未另存",result.Warning+
                        $" 将保留 {result.TargetBytes:N0} 字节。以下为原工作区完整 SHA-256，含未提交尾部。",result.SourceSha256);
                });
                return;
            }
            if(pending.Volume!=volume || pending.Source!=source || pending.Result.Generation<1 ||
                source.Destination==null)throw new IOException("恢复范围或目标已改变，请重新预览。");
            var request=source with{ExpectedWorkspace=pending.Result.SourceSha256};
            await Run(async (cancel,progress)=>
            {
                var copy=await ops.Recover(request,volume,cancel,progress);
                if(copy!=pending.Result)throw new IOException("恢复回执与本次预览不符。请保留原件，不要使用本次副本。");
                Result("已另存恢复副本，原工作区已保留",copy.Warning+
                    " 以下为副本 SHA-256。请先核对内容，保留源盘、索引和原日志。",copy.TargetSha256,source.Destination);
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
        Back.Content="取消操作";
        Meter.Visibility=Visibility.Visible;
        Meter.IsIndeterminate=true;
        Say(receiptOnly?"正在读取本机的设备凭证…":"请在 Windows 提示时确认只读访问。操作完成前请勿断开设备。");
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
            issue=receiptOnly?"已取消读取设备凭证。":"本次操作已取消。请保留原件，不要使用 .partial 文件。";
        }
        catch(Exception error){issue=Display.Error(error);}
        finally
        {
            timer.Stop();
            busy=null;
            Fields.IsEnabled=Back.IsEnabled=true;
            Back.Content="关闭";
            Meter.Visibility=Visibility.Collapsed;
            Refresh();
            if(issue!=null)Say(issue,true);
            else if(owner.IsCancellationRequested && completed)
                Say("取消时文件已保存，关闭检查通过。请保留本次回执。");
            // Never close over a device warning or a just-published digest.
            if(closeAfter && prepared==null && (canceled || issue==null && !completed))_=Dispatcher.BeginInvoke(Close);
            closeAfter=false;
        }
    }

    void Stop()
    {
        if(busy==null || busy.IsCancellationRequested)return;
        Back.IsEnabled=false;
        Say("正在停止读取，等待助手退出。请勿拔线。");
        busy.Cancel();
    }

    void ClosingDialog(object? sender,CancelEventArgs e)
    {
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

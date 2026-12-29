using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Apfs.Export;
using Apfs.Reader;
namespace Apfs.Desktop;

internal sealed class TransferFeed:IProgress<CopyProgress>
{
    CopyProgress? latest;
    public void Report(CopyProgress value)=>Interlocked.Exchange(ref latest,value);
    internal CopyProgress? Take()=>Interlocked.Exchange(ref latest,null);
}

/// Rates use the three scheduled transfer passes. Older batch rechecks,
/// skipped entries and non-transferred bytes cannot count toward speed.
internal sealed class TransferPace
{
    readonly Queue<(double Time,long Bytes)> window=new();
    double lastAdvance;
    long lastBytes;
    public (string Speed,string Estimate) Update(CopyProgress? value,double seconds)
    {
        if(value==null || value.CheckingPrevious || value.Stage==CopyStage.Finalizing || value.TotalBytes<=0 ||
            value.Failed!=0 || value.Skipped!=0 || value.Fraction>=0.9995)
        {
            window.Clear();
            return ("","");
        }
        long bytes=value.CheckedBytes;
        if(window.Count==0 || bytes<lastBytes || seconds<lastAdvance || seconds-lastAdvance>=8)
        {
            bool idle=window.Count!=0 && lastBytes==bytes && seconds>=lastAdvance+8;
            if(idle)return ("等待新进度","");
            window.Clear();
            lastBytes=bytes;
            lastAdvance=seconds;
            window.Enqueue((seconds,bytes));
            return ("","");
        }
        if(bytes>lastBytes)
        {
            lastAdvance=seconds;
            lastBytes=bytes;
            window.Enqueue((seconds,bytes));
        }
        while(window.Count>1 && (window.Count>400 || seconds-window.Peek().Time>30))window.Dequeue();
        var first=window.Peek();
        double elapsed=seconds-first.Time;
        if(elapsed<3 || bytes<=first.Bytes)return ("","");
        var rate=(bytes-first.Bytes)/elapsed;
        if(rate<1 || !double.IsFinite(rate))return ("","");
        var speed=Display.Size((long)rate)+"/秒";
        string estimate="";
        if(elapsed>=20 && value.Fraction>=0.005)
        {
            double remaining=(value.TotalBytes*3-bytes)/rate;
            if(remaining is >0 and <=86400)
                estimate=remaining<60?"数据处理约 1 分钟内":$"数据处理还需约 {Math.Ceiling(remaining/60):N0} 分钟";
        }
        return (speed,estimate);
    }
}

public partial class TransferPanel:UserControl
{
    readonly TransferPace pace=new();
    readonly SolidColorBrush accent=new(Color.FromRgb(0x20,0x5D,0xDE));
    readonly SolidColorBrush muted=new(Color.FromRgb(0x48,0x60,0x7E));
    readonly SolidColorBrush surface=new(Color.FromRgb(0xF2,0xF5,0xF9));
    readonly TransferFeed feed=new();
    CopyProgress? current;
    int lastSecond=-1;
    bool stopping;
    internal IProgress<CopyProgress> Feed=>feed;
    internal TransferPanel(CopyPlan plan)
    {
        InitializeComponent();
        Verified.Text=$"本批 {plan.TotalItems:N0} 项  ·  {Display.Size(plan.Bytes)}";
        Verified.ToolTip="一项可以是一个文件或一份附加数据。目录单独创建。";
        Amount.ToolTip="数据处理进度合计复制、来源复读和副本回读三遍。最终结果以保存的核对记录为准。";
        Passes.Visibility=Visibility.Collapsed;
        Elapsed.Text="已用时 00:00:00";
    }
    internal double? Refresh(TimeSpan elapsed,bool cancelled)
    {
        var update=feed.Take();
        if(update!=null)current=update;
        int second=(int)elapsed.TotalSeconds;
        if(update==null && lastSecond==second && cancelled==stopping)
            return Overall.IsIndeterminate?null:Overall.Value;
        lastSecond=second;
        stopping=cancelled;
        Elapsed.Text=$"已用时 {second/3600:00}:{second/60%60:00}:{second%60:00}";
        (Speed.Text,Estimate.Text)=pace.Update(cancelled?null:current,elapsed.TotalSeconds);
        if(cancelled)
        {
            StageName.Text="正在停止，请保留已写入的文件";
            EntryPath.Text="正在结束当前操作。请等到显示结果后再断开设备。";
            EntryPath.ToolTip=null;
            Passes.Visibility=EntryAmount.Visibility=Visibility.Collapsed;
            Amount.Text="";
            Overall.IsIndeterminate=true;
            return null;
        }
        if(current is not {} p)return null;
        if(update==null)return Overall.IsIndeterminate?null:Overall.Value;
        bool old=p.CheckingPrevious,finish=p.Stage==CopyStage.Finalizing;
        bool settled=!old && !finish && p.Fraction>=0.9995;
        bool uncertain=old || finish || settled || p.Total==0;
        StageName.Text=p.Stage switch
        {
            CopyStage.CheckPreviousBefore=>"开始前复查旧副本",
            CopyStage.CheckPreviousAfter=>"收尾复查旧副本",
            CopyStage.Finalizing=>"收尾检查与保存记录",
            _=>"三遍处理进度"
        };
        Overall.IsIndeterminate=uncertain;
        Overall.Value=uncertain?0:p.Fraction;
        Amount.Text=old?$"第 {p.ReviewIndex:N0} / {p.ReviewCount:N0} 项":
            uncertain?"":$"{p.Fraction:P1}";
        Verified.Text=$"核对通过 {p.Verified:N0} / {p.Total:N0} 项  ·  {Display.Size(p.VerifiedBytes)} / {Display.Size(p.TotalBytes)}";
        Verified.ToolTip=$"已核对通过 {p.VerifiedBytes:N0} 字节。每个文件和附加数据单独计数。";
        Exceptions.Text=$"跳过 {p.Skipped:N0} 项   ·   失败 {p.Failed:N0} 项";
        Exceptions.Visibility=p.Skipped+p.Failed>0?Visibility.Visible:Visibility.Collapsed;
        Passes.Visibility=p.DataPhase?Visibility.Visible:Visibility.Collapsed;
        void Mark(Border chip,TextBlock label,CopyStage phase)
        {
            bool active=p.Stage==phase;
            chip.Background=active?accent:surface;
            label.Foreground=active?Brushes.White:muted;
            AutomationProperties.SetName(label,(active?"当前步骤  ":"")+label.Text);
        }
        Mark(CopyChip,CopyLabel,CopyStage.Copying);
        Mark(SourceChip,SourceLabel,CopyStage.Rereading);
        Mark(TargetChip,TargetLabel,CopyStage.CheckingTarget);
        var path=DirectoryIndex.Label(p.Path);
        EntryPath.Text=finish?"正在确认来源状态。请等到本批结果显示后再断开设备。":
            p.DataPhase||old?path:p.Phase+"   "+path;
        EntryPath.ToolTip=finish?null:path;
        AutomationProperties.SetName(EntryPath,EntryPath.Text);
        EntryAmount.Visibility=(p.DataPhase || old && p.FileBytes>0) && p.FileLength>0?
            Visibility.Visible:Visibility.Collapsed;
        EntryAmount.Text=$"{p.Phase}    {Display.Size(p.FileBytes)} / {Display.Size(p.FileLength)}";
        return Overall.IsIndeterminate?null:Overall.Value;
    }
}

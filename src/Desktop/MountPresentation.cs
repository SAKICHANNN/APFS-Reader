using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Mount;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class MainWindow
{
    const string ForkNote="只对非压缩普通文件提供可读的独立资源分支，流名为 AFP_Resource。复制到不支持命名流的位置可能丢失分支。";
    static string SourceKind(Session s)=>s.Device!=null?"物理磁盘":
        s.SparseInfo is {} image?image.Directory?"稀疏包":"稀疏镜像":
        string.Equals(s.Location,DemoPath,StringComparison.OrdinalIgnoreCase)?"内置示例":"磁盘镜像";

    static string StreamSummary(MountedVolumes group)=>group.ResourceStreams?
        "独立资源分支已开启。"+ForkNote:"本次盘符只显示文件正文。需要保留资源分支时，请使用校验复制。";

    CheckBox ResourceOption(bool pair)
    {
        var toggle=new CheckBox{Name="IncludeResourceStreams",IsChecked=false,
            VerticalContentAlignment=VerticalAlignment.Center,FontSize=14,FontWeight=FontWeights.Medium,
            Margin=new Thickness(1,7,2,9),Foreground=Brush("#203B61"),
            Content=pair?"在两个盘符上提供 Mac 资源分支":"本次挂载提供 Mac 资源分支"};
        AutomationProperties.SetHelpText(toggle,ForkNote);
        AutomationProperties.SetAutomationId(toggle,toggle.Name);
        return toggle;
    }

    TextBlock MountReading(string caption,double fontSize,bool title=false)
    {
        var result=Body("");
        result.FontSize=fontSize;
        result.FontWeight=title?FontWeights.SemiBold:FontWeights.Normal;
        result.Foreground=Brush(title?"#183E85":"#3E5675");
        result.Margin=new Thickness(0,1,0,2);
        AutomationProperties.SetName(result,caption);
        return result;
    }
    static string ActivityLine(MountActivity sample)
    {
        string latest=sample.LastReadAgo switch
        {
            null=>"尚未返回数据",
            {TotalSeconds:<1}=>"刚刚返回数据",
            {TotalMinutes:<1} ago=>$"上次返回数据在 {(int)ago.TotalSeconds} 秒前",
            {TotalHours:<1} ago=>$"上次返回数据在 {(int)ago.TotalMinutes} 分钟前",
            {} ago=>$"上次返回数据在 {(long)ago.TotalHours:N0} 小时前"
        };
        return $"处理中 {sample.ActiveReads:N0} 次  ·  约 {sample.OpenReadHandles:N0} 个可读句柄  ·  {latest}";
    }
    // These observations are callback counts, not unique files or transfers.
    // Keep the last displayed snapshot tied to this particular mount instance.
    (MountCounters Owner,StopSnapshot Shown)? acceptedStop;
    async Task<string?> UnmountDecision(MountedVolumes group,bool offerClose)
    {
        acceptedStop=null;
        bool ready=group.Ready;
        StopSnapshot? Sample()=>!closed && Reader?.Mount==group && group.IsMounted && (!ready || group.Ready)?
            StopSnapshot.Capture(group):null;
        var approval=await ReviewUnmount(Sample,offerClose,StopAdvice(group));
        if(approval==null || Reader?.Mount!=group || closed)return null;
        acceptedStop=(group.Counters,approval.Shown);
        return approval.Action;
    }
    async void ShowMountStatus(object sender,RoutedEventArgs args)
    {
        if(OverlayOpen || Reader is not {Mount:{Ready:true} group,Failed:false} s)return;
        await Protect(async ()=>
        {
            var controls=new List<UIElement>();
            var updates=new List<Action>();
            void Add(DriveMount drive,string label,string version)
            {
                var top=MountReading(label+"只读盘",15,true);
                var totals=MountReading(label+"累计读取量",14);
                var details=MountReading(label+"活动",13);
                var denied=MountReading(label+"最近一次拒读",13);
                var fault=MountReading(label+"最近一次错误",13);
                AutomationProperties.SetAutomationId(denied,"MountDenied"+drive.Letter);
                denied.Foreground=Brush("#924509");
                AutomationProperties.SetAutomationId(totals,"MountTotal"+drive.Letter);
                AutomationProperties.SetAutomationId(details,"MountActivity"+drive.Letter);
                fault.Foreground=Brush("#924509");
                top.Text=drive.Root+"    "+label+"  ·  "+version;
                controls.Add(new Border{Padding=new Thickness(14,9,14,9),CornerRadius=new CornerRadius(9),
                    Margin=new Thickness(0,0,4,9),Background=Brush("#F0F5FC"),
                    Child=new StackPanel{Children={top,totals,details,denied,fault}}});
                updates.Add(()=>
                {
                    var counter=drive.Counters;
                    totals.Text=$"已返回 {Display.Size(counter.BytesRead)}  ·  {counter.Reads:N0} 次读取  ·  "+
                        $"拒读 {counter.DeniedDataRequests:N0} 次  ·  异常 {counter.Errors:N0} 次";
                    denied.Text=counter.LastDataDenial switch
                    {
                        MountDataDenial.FileOpen=>"最近一次拦截发生在打开文件正文时。",
                        MountDataDenial.FileRead=>"最近一次拦截发生在读取文件正文时。",
                        MountDataDenial.ResourceOpen=>"最近一次拦截发生在打开资源分支时。",
                        MountDataDenial.ResourceRead=>"最近一次拦截发生在读取资源分支时。",
                        _=>""
                    };
                    denied.Visibility=VisibleIf(denied.Text.Length!=0);
                    details.Text=ActivityLine(counter.Activity);
                    fault.Text=counter.LastError??"";
                    fault.Visibility=VisibleIf(fault.Text.Length!=0);
                });
            }
            Add(group.Current,group.Reference==null?"只读盘":"当前版",
                group.Comparison?.Current.Label??$"卷版本 {s.Catalog!.Volume.Xid}");
            if(group.Reference is {} other)Add(other,"对照版",group.Comparison!.Reference.Label);
            if(s.Catalog!.Stats.PathsToReview>0)controls.Add(Body((group.Reference==null?"":"当前版  ")+
                Display.IdentitySummary(s.Catalog.Stats)+"整卷筛选「名称与归属」可查看受影响路径。"));
            if(group.Comparison is {} pair && pair.ReferenceStats.PathsToReview>0)
                controls.Add(Body("对照版  "+Display.IdentitySummary(pair.ReferenceStats)));
            controls.Add(Facts(("来源",SourceKind(s)),("卷名",s.Catalog!.Volume.Name),
                ("Mac 资源分支",group.ResourceStreams?"开启  ·  AFP_Resource":"关闭")));
            if(s.Device is {} physical)controls.Add(Body(PhysicalDriveNotice(physical)));
            controls.Add(Body(group.ResourceStreams?ForkNote:"直接复制只保存正文。要保留独立的资源分支，请使用「校验复制到…」。"));
            controls.Add(Body("拒读表示阻止访问受限内容，异常表示读取或挂载出错。计数按收到的请求统计，预览、缓存和重试都会影响次数。不能据此判断复制是否完成。"));
            controls.Add(Body("卸载前请先在资源管理器中确认复制完成，并关闭打开的文件。"));
            void Update(){foreach(var action in updates)action();}
            Update();
            var dialog=Ask("挂载状态","\uE9D9",controls,[("stop","卸载…"),("close","返回目录")]);
            pairQuestion=dialog;
            var timer=new DispatcherTimer(DispatcherPriority.Background,Dispatcher){Interval=TimeSpan.FromSeconds(1)};
            timer.Tick+=(_,_)=>{if(!dialog.IsCompleted && group.Ready && Reader?.Mount==group)Update();};
            timer.Start();
            string? answer;
            try{answer=await dialog;}
            finally{timer.Stop();if(pairQuestion==dialog)pairQuestion=null;}
            if(answer=="stop" && Reader?.Mount==group && group.Ready && !closed)await AskToDetach(group);
        });
    }
}

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class MainWindow
{
    const string StopCountNote="拒读表示受限内容被拦截，异常表示读取或挂载出错。按本次挂载收到的请求或异常计次，不能换算成文件数，也不能证明复制完成。";

    internal sealed record StopDrive(char Letter,long Reads,long Denied,long Errors,MountActivity Activity)
    {
        internal static StopDrive Capture(DriveMount drive)
        {
            var c=drive.Counters;
            return new(drive.Letter,c.Reads,c.DeniedDataRequests,c.Errors,c.Activity);
        }
        internal bool Recent=>Activity.LastReadAgo is {TotalSeconds:<5};
        internal bool Active=>Activity.ActiveReads>0 || Activity.OpenReadHandles>0 || Recent;
        internal bool HasIncidents=>Denied>0 || Errors>0;
        internal bool NewIncidents(StopDrive prior)=>Denied>prior.Denied || Errors>prior.Errors;
        internal bool NewRisk(StopDrive prior)=>NewIncidents(prior) || Reads>prior.Reads ||
            Activity.ActiveReads>prior.Activity.ActiveReads || Activity.OpenReadHandles>prior.Activity.OpenReadHandles ||
            Recent && !prior.Recent;
        internal string Incidents=>$"拒读 {Denied:N0} 次  ·  异常 {Errors:N0} 次";
    }

    internal sealed record StopSnapshot(StopDrive Current,StopDrive? Reference=null)
    {
        internal static StopSnapshot Capture(MountedVolumes group)=>new(StopDrive.Capture(group.Current),
            group.Reference is {} other?StopDrive.Capture(other):null);
        internal string Letters=>Reference==null?Current.Letter+":":Current.Letter+": 和 "+Reference.Letter+":";
        internal bool HasIncidents=>Current.HasIncidents || Reference?.HasIncidents==true;
        internal bool Active=>Current.Active || Reference?.Active==true;
        internal bool NewRisk(StopSnapshot prior)=>Current.NewRisk(prior.Current) ||
            Reference!=null && prior.Reference!=null && Reference.NewRisk(prior.Reference);
        internal bool NewIncidents(StopSnapshot prior)=>Current.NewIncidents(prior.Current) ||
            Reference!=null && prior.Reference!=null && Reference.NewIncidents(prior.Reference);
        internal string IncidentSummary()
        {
            var parts=new List<string>();
            if(Current.HasIncidents)parts.Add($"{Current.Letter}:  {Current.Incidents}");
            if(Reference is {HasIncidents:true} other)parts.Add($"{other.Letter}:  {other.Incidents}");
            return string.Join("\n",parts);
        }
    }

    internal sealed record StopApproval(string Action,StopSnapshot Shown);

    void StopLines(List<UIElement> lines,StopSnapshot shown,StopSnapshot? previous=null)
    {
        void Add(StopDrive drive,string role,StopDrive? prior)
        {
            bool more=prior!=null && drive.Reads>prior.Reads;
            if(!drive.Active && !drive.HasIncidents && !more)return;
            var header=Body($"{drive.Letter}:\\   {role}"+(drive.HasIncidents?"   "+drive.Incidents:""));
            header.FontWeight=FontWeights.SemiBold;
            header.Foreground=Brush("#86420B");
            AutomationProperties.SetAutomationId(header,"StopCounts"+drive.Letter);
            lines.Add(header);
            if(prior!=null && drive.NewIncidents(prior))
            {
                var delta=Body($"确认期间新增拒读 {drive.Denied-prior.Denied:N0} 次，新增异常 {drive.Errors-prior.Errors:N0} 次。");
                AutomationProperties.SetAutomationId(delta,"StopChange"+drive.Letter);
                lines.Add(delta);
            }
            if(!drive.Active && !more)return;
            string detail=more?$"确认期间新增 {drive.Reads-prior!.Reads:N0} 次读取。":"";
            var activity=Body(detail+ActivityLine(drive.Activity));
            AutomationProperties.SetAutomationId(activity,"ActiveAtStop"+drive.Letter);
            lines.Add(activity);
        }
        Add(shown.Current,shown.Reference==null?"只读盘":"当前版",previous?.Current);
        if(shown.Reference!=null)Add(shown.Reference,"对照版",previous?.Reference);
        if(shown.HasIncidents)lines.Add(Body(StopCountNote));
        if(shown.Active)lines.Add(Body("卸载可能打断读取。预览和后台程序也会访问文件，如不确定请先返回。"));
    }

    // The second prompt confirms only the operation originally chosen. A busy
    // drive need not become idle to detach. Report late incidents separately.
    internal async Task<StopApproval?> ReviewUnmount(Func<StopSnapshot?> sample,bool offerClose,string advice)
    {
        async Task<string?> Prompt(StopSnapshot shown,string? action=null,StopSnapshot? previous=null)
        {
            var lines=new List<UIElement>();
            bool warning=shown.HasIncidents || shown.Active || previous!=null;
            StopLines(lines,shown,previous);
            lines.Add(Body(advice));
            lines.Add(Body(offerClose?
                "仅卸载会保留窗口中的浏览功能。若准备拔线，请同时关闭来源，再从 Windows 安全移除设备。":
                "只会移除本程序创建的盘符。若准备拔线，请关闭当前来源，再从 Windows 安全移除设备。"));
            (string,string)[] choices=action!=null?
                [("cancel","返回"),(action,action switch{"keep"=>"仍然仅卸载","close"=>"仍然卸载并关闭来源",_=>"仍然卸载"})]:
                offerClose?[("cancel","返回"),("keep","仅卸载"),("close","卸载并关闭来源")]:
                    [("cancel","返回"),("unmount","卸载")];
            var prompt=Ask(previous==null?"卸载 "+shown.Letters:"卸载前状态已变化",warning?"\uE7BA":"\uE8CD",
                lines,choices,warning,primaryAnswer:warning?"cancel":null);
            pairQuestion=prompt;
            try{return await prompt;}
            finally{if(pairQuestion==prompt)pairQuestion=null;}
        }

        if(sample() is not {} shown)return null;
        var answer=await Prompt(shown);
        if(answer is not ("keep" or "close" or "unmount") || sample() is not {} current ||
            current.Letters!=shown.Letters)return null;
        if(!current.NewRisk(shown))return new(answer,shown);
        if(await Prompt(current,answer,shown)!=answer || sample()?.Letters!=current.Letters)return null;
        return new(answer,current);
    }

    internal async Task ShowUnmountResult(StopSnapshot shown,StopSnapshot before,StopSnapshot final,bool readable)
    {
        const string ending="仅为本次挂载最后采样，不能据此判断复制结果。";
        if(final.NewIncidents(shown))
        {
            var lines=new List<UIElement>{Body("上次显示计数后又记录了拒读或异常。请在目标位置核对副本，重要文件可使用校验复制。")};
            void Row(StopDrive prior,StopDrive last)
            {
                if(!last.HasIncidents)return;
                var line=Body($"{last.Letter}:   卸载前  {prior.Incidents}\n        卸载后  {last.Incidents}");
                AutomationProperties.SetAutomationId(line,"StopResult"+last.Letter);
                lines.Add(line);
            }
            Row(before.Current,final.Current);
            if(before.Reference!=null && final.Reference!=null)Row(before.Reference,final.Reference);
            lines.Add(Body(StopCountNote));
            lines.Add(Body("以上为最后可获得的计数。卸载盘符不会自动弹出设备。"));
            await Ask("只读盘符已卸载","\uE7BA",lines,warning:true);
            return;
        }
        string message=readable?"只读盘符已卸载。仍可在此窗口浏览文件。":"只读盘符已卸载。来源已停止读取。";
        Toast(final.HasIncidents?message+"\n"+final.IncidentSummary()+"\n"+ending:message);
    }
}

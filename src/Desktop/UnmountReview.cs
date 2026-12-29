using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class MainWindow
{
    static string StopCountNote=>VolumeText.FinalCounters;

    internal sealed record StopDrive(char? Letter,long Reads,long Denied,long Errors,MountActivity Activity,MountCounters? Owner=null)
    {
        internal static StopDrive Capture(DriveMount drive)
        {
            var c=drive.Counters;
            return new(drive.DriveLetter,c.Reads,c.DeniedDataRequests,c.Errors,c.Activity,c);
        }
        internal string Id=>Letter?.ToString()??"Folder";
        internal string Label=>Letter is char c?c+":":VolumeText.TemporaryFolder;
        internal bool SameMount(StopDrive prior)=>ReferenceEquals(Owner,prior.Owner) && Letter==prior.Letter;
        internal bool Recent=>Activity.LastReadAgo is {TotalSeconds:<5};
        internal bool Active=>Activity.ActiveReads>0 || Activity.OpenReadHandles>0 || Recent;
        internal bool HasIncidents=>Denied>0 || Errors>0;
        internal bool NewIncidents(StopDrive prior)=>Denied>prior.Denied || Errors>prior.Errors;
        internal bool NewRisk(StopDrive prior)=>NewIncidents(prior) || Reads>prior.Reads ||
            Activity.ActiveReads>prior.Activity.ActiveReads || Activity.OpenReadHandles>prior.Activity.OpenReadHandles ||
            Recent && !prior.Recent;
        internal string Incidents=>VolumeText.ErrorCounts(Denied,Errors);
    }

    internal sealed record StopSnapshot(StopDrive Current,StopDrive? Reference=null)
    {
        internal static StopSnapshot Capture(MountedVolumes group)=>new(StopDrive.Capture(group.Current),
            group.Reference is {} other?StopDrive.Capture(other):null);
        internal bool Folder=>Current.Letter==null;
        internal bool SameMount(StopSnapshot prior)=>Current.SameMount(prior.Current) &&
            (Reference==null?prior.Reference==null:prior.Reference!=null && Reference.SameMount(prior.Reference));
        internal string Letters=>Reference==null?Current.Label:Current.Letter+VolumeText.And+Reference.Letter+":";
        internal bool HasIncidents=>Current.HasIncidents || Reference?.HasIncidents==true;
        internal bool Active=>Current.Active || Reference?.Active==true;
        internal bool NewRisk(StopSnapshot prior)=>Current.NewRisk(prior.Current) ||
            Reference!=null && prior.Reference!=null && Reference.NewRisk(prior.Reference);
        internal bool NewIncidents(StopSnapshot prior)=>Current.NewIncidents(prior.Current) ||
            Reference!=null && prior.Reference!=null && Reference.NewIncidents(prior.Reference);
        internal string IncidentSummary()
        {
            var parts=new List<string>();
            if(Current.HasIncidents)parts.Add($"{Current.Label}  {Current.Incidents}");
            if(Reference is {HasIncidents:true} other)parts.Add($"{other.Label}  {other.Incidents}");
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
            var title=drive.Letter.HasValue?$"{drive.Label}\\   {role}":VolumeText.ReadOnlyFolder;
            var header=Body(title+(drive.HasIncidents?"   "+drive.Incidents:""));
            header.FontWeight=FontWeights.SemiBold;
            header.Foreground=Brush("#86420B");
            AutomationProperties.SetAutomationId(header,"StopCounts"+drive.Id);
            lines.Add(header);
            if(prior!=null && drive.NewIncidents(prior))
            {
                var delta=Body(VolumeText.NewErrors(drive.Denied-prior.Denied,drive.Errors-prior.Errors));
                AutomationProperties.SetAutomationId(delta,"StopChange"+drive.Id);
                lines.Add(delta);
            }
            if(!drive.Active && !more)return;
            string detail=more?VolumeText.NewReads(drive.Reads-prior!.Reads):"";
            var activity=Body(detail+ActivityLine(drive.Activity));
            AutomationProperties.SetAutomationId(activity,"ActiveAtStop"+drive.Id);
            lines.Add(activity);
        }
        Add(shown.Current,shown.Reference==null?VolumeText.ReadOnlyDrive:VolumeText.Current,previous?.Current);
        if(shown.Reference!=null)Add(shown.Reference,VolumeText.Reference,previous?.Reference);
        if(shown.HasIncidents)lines.Add(Body(StopCountNote));
        if(shown.Active)lines.Add(Body(VolumeText.ActiveRisk));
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
                VolumeText.DisconnectOnlyHint:
                shown.Folder?VolumeText.FolderDisconnectHint:VolumeText.DisconnectHint));
            (string,string)[] choices=action!=null?
                [("cancel",VolumeText.Return),(action,action switch{"keep"=>VolumeText.ForceOnly,"close"=>VolumeText.ForceClose,_=>VolumeText.ForceDisconnect})]:
                offerClose?[("cancel",VolumeText.Return),("keep",VolumeText.Only),("close",VolumeText.CloseSource)]:
                    [("cancel",VolumeText.Return),("unmount",VolumeText.Disconnect)];
            var prompt=Ask(previous==null?VolumeText.DisconnectPrefix+shown.Letters:VolumeText.Changed,warning?"\uE7BA":"\uE8CD",
                lines,choices,warning,primaryAnswer:warning?"cancel":null);
            pairQuestion=prompt;
            try{return await prompt;}
            finally{if(pairQuestion==prompt)pairQuestion=null;}
        }

        if(sample() is not {} shown)return null;
        var answer=await Prompt(shown);
        if(answer is not ("keep" or "close" or "unmount") || sample() is not {} current ||
            !current.SameMount(shown))return null;
        if(!current.NewRisk(shown))return new(answer,shown);
        if(await Prompt(current,answer,shown)!=answer || sample()?.SameMount(current)!=true)return null;
        return new(answer,current);
    }

    internal async Task ShowUnmountResult(StopSnapshot shown,StopSnapshot before,StopSnapshot final,bool readable)
    {
        string ending=VolumeText.SampleWarning;
        if(final.NewIncidents(shown))
        {
            var lines=new List<UIElement>{Body(VolumeText.LastCheck)};
            void Row(StopDrive prior,StopDrive last)
            {
                if(!last.HasIncidents)return;
                var line=Body(VolumeText.BeforeAfter(last.Letter?.ToString()??VolumeText.TemporaryFolder,prior.Incidents,last.Incidents));
                AutomationProperties.SetAutomationId(line,"StopResult"+last.Id);
                lines.Add(line);
            }
            Row(before.Current,final.Current);
            if(before.Reference!=null && final.Reference!=null)Row(before.Reference,final.Reference);
            lines.Add(Body(StopCountNote));
            lines.Add(Body(VolumeText.FinalCounts));
            await Ask(final.Folder?VolumeText.FolderDone:VolumeText.Done,"\uE7BA",lines,warning:true);
            return;
        }
        string message=final.Folder?VolumeText.FolderResult(readable):
            readable?VolumeText.DoneBrowse:VolumeText.DoneStop;
        Toast(final.HasIncidents?message+"\n"+final.IncidentSummary()+"\n"+ending:message);
    }
}

using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Mount;
using Apfs.Reader;
namespace Apfs.Desktop;

public partial class MainWindow
{
    static string ForkNote=>VolumeText.ForkNote;
    static string SourceKind(Session s)=>s.Device!=null?VolumeText.Physical:
        s.SparseInfo is {} image?image.Directory?VolumeText.Bundle:VolumeText.Sparse:
        string.Equals(s.Location,DemoPath,StringComparison.OrdinalIgnoreCase)?VolumeText.Demo:VolumeText.Image;

    static string StreamSummary(MountedVolumes group)=>group.ResourceStreams?
        VolumeText.ForkOn+ForkNote:VolumeText.ForkOff;

    CheckBox ResourceOption(bool pair)
    {
        var toggle=new CheckBox{Name="IncludeResourceStreams",IsChecked=false,
            VerticalContentAlignment=VerticalAlignment.Center,FontSize=14,FontWeight=FontWeights.Medium,
            Margin=new Thickness(1,7,2,9),Foreground=Brush("#203B61"),
            Content=pair?VolumeText.BothForks:VolumeText.Forks};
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
            null=>VolumeText.NoData,
            {TotalSeconds:<1}=>VolumeText.JustNow,
            {TotalMinutes:<1} ago=>VolumeText.Seconds((int)ago.TotalSeconds),
            {TotalHours:<1} ago=>VolumeText.Minutes((int)ago.TotalMinutes),
            {} ago=>VolumeText.Hours((long)ago.TotalHours)
        };
        return VolumeText.Activity(sample.ActiveReads,sample.OpenReadHandles,latest);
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
                string id=drive.DriveLetter?.ToString()??"Folder";
                var top=MountReading(label,15,true);
                var totals=MountReading(label+VolumeText.ReadTotal,14);
                var details=MountReading(label+VolumeText.ActivityLabel,13);
                var denied=MountReading(label+VolumeText.LastDenial,13);
                var fault=MountReading(label+VolumeText.LastError,13);
                AutomationProperties.SetAutomationId(denied,"MountDenied"+id);
                denied.Foreground=Brush("#924509");
                AutomationProperties.SetAutomationId(totals,"MountTotal"+id);
                AutomationProperties.SetAutomationId(details,"MountActivity"+id);
                fault.Foreground=Brush("#924509");
                top.Text=(drive.UsesFolder?"":drive.Root+"    ")+label+"  ·  "+version;
                controls.Add(new Border{Padding=new Thickness(14,9,14,9),CornerRadius=new CornerRadius(9),
                    Margin=new Thickness(0,0,4,9),Background=Brush("#F0F5FC"),
                    Child=new StackPanel{Children={top,totals,details,denied,fault}}});
                updates.Add(()=>
                {
                    var counter=drive.Counters;
                    totals.Text=VolumeText.Returned(Display.Size(counter.BytesRead),counter.Reads)+
                        VolumeText.ErrorCounts(counter.DeniedDataRequests,counter.Errors);
                    denied.Text=counter.LastDataDenial switch
                    {
                        MountDataDenial.FileOpen=>VolumeText.BlockOpen,
                        MountDataDenial.FileRead=>VolumeText.BlockRead,
                        MountDataDenial.ResourceOpen=>VolumeText.BlockOpenFork,
                        MountDataDenial.ResourceRead=>VolumeText.BlockReadFork,
                        _=>""
                    };
                    denied.Visibility=VisibleIf(denied.Text.Length!=0);
                    details.Text=ActivityLine(counter.Activity);
                    fault.Text=counter.LastError??"";
                    fault.Visibility=VisibleIf(fault.Text.Length!=0);
                });
            }
            Add(group.Current,group.UsesFolder?VolumeText.ReadOnlyFolder:group.Reference==null?VolumeText.ReadOnlyDrive:VolumeText.Current,
                group.Comparison?.Current.Label??VolumeText.VolumeVersion(s.Catalog!.Volume.Xid));
            if(group.Reference is {} other)Add(other,VolumeText.Reference,group.Comparison!.Reference.Label);
            if(s.Catalog!.Stats.PathsToReview>0)controls.Add(Body((group.Reference==null?"":VolumeText.CurrentPrefix)+
                Display.IdentitySummary(s.Catalog.Stats)+VolumeText.CheckAffected));
            if(group.Comparison is {} pair && pair.ReferenceStats.PathsToReview>0)
                controls.Add(Body(VolumeText.ReferencePrefix+Display.IdentitySummary(pair.ReferenceStats)));
            controls.Add(Facts((VolumeText.Source,SourceKind(s)),(VolumeText.Name,s.Catalog!.Volume.Name),
                (VolumeText.MacForks,group.ResourceStreams?VolumeText.Enabled:VolumeText.Off)));
            if(s.Device is {} physical)controls.Add(Body(PhysicalDriveNotice(physical)));
            controls.Add(Body(group.ResourceStreams?ForkNote:VolumeText.ForkCopy));
            controls.Add(Body(VolumeText.Counters));
            controls.Add(Body(VolumeText.FinishInExplorer));
            void Update(){foreach(var action in updates)action();}
            Update();
            var dialog=Ask(group.UsesFolder?VolumeText.FolderStatus:VolumeText.MountStatus,"\uE9D9",controls,[("stop",VolumeText.DisconnectMore),("close",VolumeText.ReturnFolder)]);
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

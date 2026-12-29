using System.IO;
using System.Windows;
using System.Windows.Controls;
using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

internal sealed record AvailableDisks(IReadOnlyList<Target> Targets,int Skipped);
internal sealed class HomeSessionState
{
    internal readonly Dictionary<Guid,(DriveRequest Request,DriveStatus Expected)> Connections=[];
}

internal sealed record HomeDisk(Target Target,string Title,string Subtitle,int Index,DriveStatus? Opened=null,bool Editing=false)
{
    public char? Connected=>Opened?.Letter;
    public string Id=>"OpenHomeDisk"+Index;
    public string EditId=>"EditHomeDisk"+Index;
    public string EditAction=>DriveText.EditAction(Title,Subtitle);
    public Visibility LocalEdit=>!Editing && Connected==null && Target.Size is >0 and <=(16L<<40)?
        Visibility.Visible:Visibility.Collapsed;
    public string OpenLabel=>Connected is {} letter?DriveText.OpenShort(letter):DriveText.OpenExplorer;
    public string Action=>DriveText.RevealAction(Title,Subtitle);
}

// Construction is offline. Only the find button invokes the device inventory.
// Tests supply local fixtures and an inert replacement for Explorer.
internal sealed record DriveHomeOperations(
    Func<CancellationToken,Task<AvailableDisks>> Find,
    Func<DriveRequest,CancellationToken,IProgress<string>,ChooseReadOnlyVolume,Task<DriveStatus>> Connect,
    Func<DriveStatus,CancellationToken,Task<DriveStatus>> Confirm,Action<string> Reveal)
{
    internal static DriveHomeOperations Local {get;}=new(
        cancel=>Task.Run(()=>
        {
            var scan=Discovery.Inspect(cancel);
            return new AvailableDisks(scan.Targets,scan.Skipped.Count);
        },cancel),
        (request,cancel,progress,choose)=>Task.Run(()=>request.Demo?
            DriveController.StartAsync(request,cancel,progress):
            DriveController.OpenReadOnlyAsync(request,choose,cancel,progress),cancel),
        DriveController.ConfirmOpenAsync,MainWindow.OpenFolder);
}

public partial class DriveCenter
{
    internal DriveHomeOperations HomeOps {get;init;}=DriveHomeOperations.Local;
    internal bool Everyday {get;private set;}
    HomeSessionState homeState=new();
    Dictionary<Guid,(DriveRequest Request,DriveStatus Expected)> homeSessions=>homeState.Connections;

    string? HomeDiskName(DriveStatus status)=>homeSessions.TryGetValue(status.SessionId,out var saved) &&
        DriveController.SameConnection(saved.Expected,status)?saved.Request.Device?.Model:null;

    void EndHomeSelection()
    {
        HomeDisks.ItemsSource=null;
        ResetHomePrompt();
        Scroll.ScrollToTop();
    }

    void HomeModeClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing)return;
        if(!Everyday && (pendingRecovery!=null || RecoveryPane.IsVisible))
        {
            Say(DriveText.PendingRecovery,true);
            return;
        }
        ShowHome(!Everyday);
        if(Everyday)FindDisks.Focus();else Sources.Focus();
        Say(Everyday?DriveText.BrowsingHint:DriveText.SourceHint);
    }

    internal void ShowHome(bool enabled)
    {
        if(Everyday==enabled && ChangeView.Content as string==(enabled?DriveText.Advanced:DriveText.Home))return;
        Everyday=enabled;
        bool advanced=!enabled;
        ChangeView.Margin=enabled?new Thickness(0):new Thickness(0,0,8,0);
        HomeArt.Visibility=HomeBrand.Visibility=enabled && !contrastEnabled?Visibility.Visible:Visibility.Collapsed;
        HomeEdit.Visibility=HomeCreate.Visibility=Home.Visibility=enabled?Visibility.Visible:Visibility.Collapsed;
        ToolsPanel.Visibility=ContinueNative.Visibility=CreateNative.Visibility=advanced?Visibility.Visible:Visibility.Collapsed;
        ChangeView.Content=enabled?DriveText.Advanced:DriveText.Home;
        ChangeView.Tag=enabled?"\uE713":"\uE80F";
        TitleLine.Text=enabled?"APFS Reader":DriveText.Drives;
        Title=enabled?DriveText.HomeTitle:DriveText.WindowTitle;
        SubtitleLine.Text=enabled?DriveText.HomeSubtitle:DriveText.BackgroundSubtitle;
        EmptyArt.Visibility=enabled?Visibility.Collapsed:Visibility.Visible;
        EmptyTitle.Text=enabled?DriveText.NothingOpen:DriveText.NoDrives;
        EmptyMessage.Text=enabled?DriveText.ThisPcHint:
            DriveText.TryOpening;
        BottomHint.Text=enabled?DriveText.CloseWindowHint:
            DriveText.BackgroundScope;
        if(!enabled)HomeDisks.ItemsSource=null;
        if(enabled)HistoryPanel.IsExpanded=false;
        RefreshSaved();
        ResetHomePrompt();
        RenderCards(Cards.Items.OfType<DriveCard>().Select(c=>c.Status).ToArray());
        Scroll.ScrollToTop();
    }

    void RenderCards(IReadOnlyList<DriveStatus> volumes)
    {
        Cards.ItemsSource=volumes.Select(v=>new DriveCard(v,Everyday,HomeDiskName(v))).ToArray();
        BottomHint.Visibility=Everyday && volumes.Count==0?Visibility.Collapsed:Visibility.Visible;
        ListTitle.Text=Everyday?(volumes.Count==0?DriveText.MyDrives:DriveText.OpenCount(volumes.Count)):
            unverified.Count==0?DriveText.BackgroundCount(volumes.Count):DriveText.VerifiedCount(volumes.Count);
        if(Everyday && HomeDisks.ItemsSource==null)ResetHomePrompt();
        Empty.Visibility=volumes.Count==0 && unverified.Count==0?Visibility.Visible:Visibility.Collapsed;
    }

    void ResetHomePrompt()
    {
        HomeTitle.Text=Cards.Items.Count>0?DriveText.OpenAnother:DriveText.OpenMac;
        HomePrompt.Text=DriveText.DrivePrompt;
        FindDisks.Content=DriveText.FindDisks;
        ScanNote.Visibility=Visibility.Collapsed;
    }

    async void FindDisksClick(object sender,RoutedEventArgs e)=>await FindHomeDisks();

    internal Task FindHomeDisks()=>Run(async cancel=>
    {
        if(!Everyday)return;
        HomeDisks.ItemsSource=null;
        ResetHomePrompt();
        Say(DriveText.FindingDisks);
        var found=await HomeOps.Find(cancel);
        cancel.ThrowIfCancellationRequested();
        await Populate(cancel);
        cancel.ThrowIfCancellationRequested();
        var eligible=found.Targets.Where(t=>!t.Ambiguous(found.Targets) && t.HasHardwareToken).ToArray();
        var items=new List<HomeDisk>();
        foreach(var t in eligible)
        {
            t.Validate();
            string name=Label(t.Model).Trim();
            if(name.Length==0)name=DriveText.MacDisk;
            string details=Display.Size(t.Size);
            if(t.WindowsDriveLetter is {} known)details+=DriveText.LetterSuffix(known);
            if(eligible.Length>1 && eligible.Any(x=>!ReferenceEquals(x,t) &&
                (x.DiskNumber==t.DiskNumber || Label(x.Model).Trim()==Label(t.Model).Trim() && x.Size==t.Size)))
                details+=DriveText.DiskPartSuffix(t.DiskNumber,t.PartitionNumber);
            var active=Cards.Items.OfType<DriveCard>().FirstOrDefault(c=>
                homeSessions.TryGetValue(c.Status.SessionId,out var prior) && prior.Request.Device is {} knownDisk &&
                knownDisk.Matches(t) && DriveController.SameConnection(prior.Expected,c.Status));
            if(active!=null)details+=DriveText.OpenSuffix(active.Letter);
            var local=Cards.Items.Cast<DriveCard>().FirstOrDefault(c=>
                c.Status.DeviceWorkspace?.PartitionId==t.PartitionId);
            if(local!=null)details+=DriveText.EditSuffix(local.Letter);
            items.Add(new(t,name,details,items.Count,active?.Status,local!=null));
        }
        HomeDisks.ItemsSource=items;
        int omitted=found.Targets.Count+found.Skipped-items.Count;
        FindDisks.Content=DriveText.FindAgain;
        HomeTitle.Text=items.Count==0?DriveText.NoDisks:DriveText.SelectDisk;
        HomePrompt.Text=items.Count==0?DriveText.CheckCable:
            DriveText.VerifyLocation;
        ScanNote.Visibility=omitted>0?Visibility.Visible:Visibility.Collapsed;
        ScanNote.Text=omitted>0?DriveText.SkippedSummary(omitted):"";
        Say(items.Count==0?DriveText.NoneFound:DriveText.ChooseByCapacity);
    });

    async void OpenDiskClick(object sender,RoutedEventArgs e)
    {
        if(sender is Button{DataContext:HomeDisk disk})await OpenHomeDisk(disk);
    }
    internal Task OpenHomeDisk(HomeDisk disk)=>OpenFromHome(new(){Device=disk.Target},disk);

    async void HomeImageClick(object sender,RoutedEventArgs e)
    {
        if(!Everyday || running!=null || closing)return;
        try
        {
            var dialog=ImagePicker();
            dialog.Filter=LocalDriveText.HomeFilter;
            if(dialog.ShowDialog(this)==true)await OpenHomeImage(dialog.FileName);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    async void SampleClick(object sender,RoutedEventArgs e)=>await OpenFromHome(new(){Demo=true});

    internal static OpenFileDialog ImagePicker()=>new(){Title=DriveText.ChooseImage,DereferenceLinks=false,AddToRecent=false,
        Multiselect=false,CheckFileExists=true,Filter=DriveText.ImageFilter};

    internal Task OpenFromHome(DriveRequest input,HomeDisk? disk=null)=>Run(async cancel=>
    {
        if(!Everyday || pendingRecovery!=null)return;
        // Build the read-only request from scratch. Advanced checkboxes, paths,
        // versions and permissions must never carry over into this action.
        DriveRequest request;
        if(disk!=null)
        {
            if(!HomeDisks.Items.Cast<HomeDisk>().Any(x=>ReferenceEquals(x,disk)) ||
                !ReferenceEquals(disk.Target,input.Device) || !disk.Target.HasHardwareToken)
                throw new IOException(DriveText.ListChanged);
            request=new(){Device=disk.Target};
        }
        else if(input.Demo && input.Device==null && input.Images.Length==0)request=new(){Demo=true};
        else if(input is {Demo:false,Device:null,Images:[var path]})request=new(){Images=[path]};
        else throw new ArgumentException(DriveText.Reselect);
        // Take a snapshot before Populate prunes detached sessions. A click
        // on "Open T:" must never silently turn into a new mount request.
        var known=homeSessions.Values.Where(pair=>pair.Request.Demo==request.Demo &&
            pair.Request.Images.SequenceEqual(request.Images,StringComparer.Ordinal) &&
            (pair.Request.Device==null?request.Device==null:
                request.Device!=null && pair.Request.Device.Matches(request.Device))).ToArray();
        Say(DriveText.CheckingDrives);
        await Populate(cancel);
        cancel.ThrowIfCancellationRequested();
        var active=Cards.Items.Cast<DriveCard>().Select(c=>c.Status).ToArray();
        if(known.Length>1 || disk?.Opened is {} chosen &&
            (known.Length!=1 || !DriveController.SameConnection(chosen,known[0].Expected)))
            throw new IOException(DriveText.ConnectionChanged);
        if(known.Length==1)
        {
            var expected=known[0].Expected;
            if(unverified.Contains(expected.Letter))
                throw new IOException(DriveText.RetryLetter(expected.Letter));
            var existing=active.SingleOrDefault(v=>v.SessionId==expected.SessionId);
            if(existing==null || !DriveController.SameConnection(expected,existing))
                throw new IOException(DriveText.RefreshDrive);
            EndHomeSelection();
            await RevealChecked(expected,cancel);
            return;
        }
        var similar=PossibleConnections(request,active);
        if(similar.Length!=0)
        {
            int choice=await ChooseConnection(request,similar,FreeHomeLetter(active)!=default,cancel);
            await Populate(cancel);
            cancel.ThrowIfCancellationRequested();
            active=Cards.Items.Cast<DriveCard>().Select(c=>c.Status).ToArray();
            var current=PossibleConnections(request,active);
            if(current.Length!=similar.Length ||
                !similar.Zip(current,DriveController.SameConnection).All(same=>same))
                throw new IOException(DriveText.RefreshDrive);
            if(choice<similar.Length)
            {
                // The user selected a particular drive. A name match does not
                // establish the identity of the new input or grant edit access.
                EndHomeSelection();
                await RevealChecked(similar[choice],cancel);
                return;
            }
        }
        if(MountRuntime.Version==null)throw new IOException(DriveText.LettersRequireWinFsp);
        char letter=FreeHomeLetter(active);
        if(letter==default)throw new IOException(DriveText.NoFreeLetters);
        request=request with{Letter=letter};
        Say(disk==null?DriveText.OpeningFiles:DriveText.BridgeHint);
        var owner=running;
        bool finished=false;
        var progress=new Progress<string>(_=>
        {
            if(!finished && selection==null && running==owner && !cancel.IsCancellationRequested)
                Say(disk==null?DriveText.LoadingDirectory:DriveText.Connecting);
        });
        DriveStatus confirmed;
        try{confirmed=await HomeOps.Connect(request,cancel,progress,ChooseVolume);}
        finally{finished=true;}
        // From here the new drive may already be independent of this window.
        // Never say "canceled" or open another disk on late cancellation.
        try
        {
            if(confirmed.Letter!=letter || !confirmed.ReadOnly || confirmed.NeedsAttention ||
                confirmed.SourceKind!=(disk!=null?"device":request.Demo?"demo":"image") ||
                confirmed.WorkspaceName!=null || confirmed.NativeTargetName!=null || confirmed.ResourceStreams ||
                confirmed.DeviceWorkspace!=null || confirmed.Snapshot!=null || confirmed.PublishedWorkspace ||
                confirmed.Capacity<=0 || disk!=null && confirmed.Capacity>disk.Target.Size ||
                !DriveController.SameConnection(confirmed,confirmed))
                throw new IOException(DriveText.WrongReadOnly);
            if(!homeSessions.TryAdd(confirmed.SessionId,(request,confirmed)))
                throw new IOException(DriveText.AlreadyConnected);
            EndHomeSelection();
            await Populate(CancellationToken.None);
            var match=Cards.Items.Cast<DriveCard>().SingleOrDefault(c=>DriveController.SameConnection(confirmed,c.Status));
            if(match==null)throw new IOException(DriveText.LetterUnconfirmed);
            Cards.UpdateLayout();
            (Cards.ItemContainerGenerator.ContainerFromItem(match) as FrameworkElement)?.BringIntoView();
            if(closing || cancel.IsCancellationRequested)
            {
                closing=false;
                Say(DriveText.ExplorerPending(letter));
                return;
            }
            await RevealChecked(match.Status,cancel);
        }
        catch(Exception error)
        {
            closing=false;
            Say(DriveText.RefreshConnected(letter)+
                (error is OperationCanceledException?"":Display.Error(error)),true);
        }
    });

    async Task RevealChecked(DriveStatus status,CancellationToken cancel,string? rememberOpening=null)
    {
        var current=await HomeOps.Confirm(status,cancel);
        cancel.ThrowIfCancellationRequested();
        if(closing || current==null || !DriveController.SameConnection(status,current))
            throw new IOException(DriveText.LetterReused);
        if(rememberOpening!=null)
        {
            if(!current.LocalDrive || !localSessions.TryGetValue(current.SessionId,out var tracked) ||
                tracked.Inputs.Expected!=rememberOpening || !DriveController.SameConnection(tracked.Start,current))
                throw new IOException(DriveText.ReceiptChanged);
            localSessions[current.SessionId]=(tracked.Start,tracked.Inputs,true);
        }
        HomeOps.Reveal(current.Root);
        string hint=DriveCard.ReviewHint(current);
        if(hint=="" && current.LocalPreviewChecked==false)hint=LocalDriveText.PreviewRisk;
        if(hint=="" && current.LocalPreviewGeneration is long step)hint=HistoryText.Version(step);
        bool autoSave=current.LocalDrive && localSessions.TryGetValue(current.SessionId,out var owned) &&
            owned.Remember && DriveController.SameConnection(owned.Start,current);
        Say(DriveText.AskedExplorer(current.Letter)+
            (hint!=""?hint:current.ReadOnly?DriveText.BrowseCopy:
                autoSave?LocalDriveText.AutoFinish:current.LocalDrive?LocalDriveText.Finish:DriveText.FinishFirst),hint!="");
    }
}

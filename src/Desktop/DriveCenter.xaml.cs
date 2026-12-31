using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Desktop;

internal sealed record DriveChoice(string Name,string Hint,DriveRequest Request,string Warning="",bool Review=false)
{
    internal DeviceVolume? CurrentDeviceVolume {get;init;}
    public override string ToString()=>Name;
}

internal sealed class DriveCard(DriveStatus status,bool home=false,string? hardware=null)
{
    public DriveStatus Status {get;}=status;
    public string Letter=>Status.Letter+":";
    public string Volume=>DriveCenter.Label(Status.VolumeName);
    bool Native=>Status.NativeTargetName!=null;
    public string DetailsTitle=>home?DriveText.Details:DriveText.ReadStatistics;
    public string Mode=>Status.NativeExistingSha256!=null?DriveText.CopyMode:
        home?(Status.ReadOnly?DriveText.ReadOnly:Native?DriveText.Editable:DriveText.LocalMode):
        Status.ReadOnly?DriveText.ReadOnly:Status.NativeHistoryStartXid!=null?DriveText.ContinueVolume:
        Status.NativePreviousSha256!=null?DriveText.Continue:Native?DriveText.NewVolume:
        Status.DeviceWorkspace!=null?DriveText.LocalReadOnly:DriveText.LocalChanges;
    int? LocalCount=>Status is {LocalDrive:true,LocalItemCount:>=0 and <=LocalDrives.MaxEntries}?
        Status.LocalItemCount:null;
    public TextWrapping DetailWrap=>LocalCount.HasValue?TextWrapping.Wrap:TextWrapping.NoWrap;
    string LocalSpace=>Status.LocalCapacityBytes is long capacity?
        DriveText.FreeOf(DriveSpace.Format(Status.WorkspaceFreeBytes??0),DriveSpace.Format(capacity)):
        DriveText.FreeSpace(DriveSpace.Format(Status.WorkspaceFreeBytes??0));
    public string Details=>Status.LocalPreviewGeneration is long step?
        HistoryText.Version(step)+"  ·  "+DriveCenter.Label(Status.SourceName):
        Status.LocalPreviewChecked is bool verified?
        (verified?LocalDriveText.PreviewChecked:LocalDriveText.PreviewInspect)+"  ·  "+DriveCenter.Label(Status.SourceName):
        Status.LocalDrive?
        LocalSpace+
        (LocalCount is int count?"  ·  "+DriveText.ItemCount(count,LocalDrives.MaxEntries):""):
        home?(Native?DriveText.FreeSpace(Display.Size(Status.NativeFreeBytes??0)):
        (Status.SourceKind=="demo"?DriveText.DemoName:Status.SourceKind=="device"?
            DriveCenter.Label(string.IsNullOrWhiteSpace(hardware)?DriveText.MacDisk:hardware):DriveCenter.Label(DriveText.Source(Status)))+"  ·  "+Display.Size(Status.Capacity)):Native?DriveText.FreeOf(Display.Size(Status.NativeFreeBytes??0),Display.Size(Status.NativeCapacityBytes??0))+
        DriveText.CheckpointSuffix(Status.NativeXid):DriveCenter.Label(DriveText.Source(Status))+"  ·  "+
        (Status.Snapshot is {} sx?DriveText.SnapshotPrefix+sx:DriveText.VersionPrefix+Status.VolumeXid)+"  ·  "+Display.Size(Status.Capacity);
    public string Activity=>home?(Status.OpenReadHandles+Status.ActiveReads>0?
        DriveText.InUseHint:ReviewHint(Status)!=""?
        DriveText.CloseFilesHint:Status.ReadOnly?DriveText.ReadOnlyHint:
        Native?DriveText.FinishHint:Status.LocalDrive?DriveText.LocalDriveHint:DriveText.LocalHint):(Status.OpenReadHandles+Status.ActiveReads>0?
        DriveText.CurrentRequests(Status.OpenReadHandles,Status.ActiveReads):
        Status.LastReadAgo.HasValue?DriveText.Idle:DriveText.NoReads)+
        DriveText.BytesRead(Display.Size(Status.BytesRead))+(Status.ResourceStreams?DriveText.ResourcesSuffix:"");
    public Visibility ShowLocal=>Status.ReadOnly?Visibility.Collapsed:Visibility.Visible;
    public Visibility ShowSave=>NativeImages.CanDetachAndSave(Status)?Visibility.Visible:Visibility.Collapsed;
    public string SaveId=>"Save-"+Session;
    public string SaveAction=>DriveText.SaveOnDisconnect(Letter);
    string NativeState=>Status.NativeGeneration==Status.WorkspaceGeneration?
        DriveText.VerifiedCommit(Status.NativeGeneration):DriveText.PendingChanges;
    string LocalRoom=>Status.WorkspaceFreeBytes is long n?DriveText.EditSpace(Display.Size(n)):"";
    public string LocalState=>Status.ReadOnly?"":Status.LocalDrive?
        DriveText.KeepPair(DriveCenter.Label(Status.SourceName),DriveCenter.Label(Status.WorkspaceName??"")):home?(Native?DriveText.SaveTo(DriveCenter.Label(Status.NativeTargetName!)):
        LocalRoom+DriveText.KeepLocal(DriveCenter.Label(Status.WorkspaceName??""))):Native?
        DriveText.FinalizeFile(NativeState,DriveCenter.Label(Status.NativeTargetName!)):
        $"{DriveCenter.Label(Status.WorkspaceName??"")}   ·   "+
        DriveText.LocalCommit(Status.WorkspaceGeneration,Display.Size(Status.WorkspaceBytes));
    // Counters describe requests to this connection, never a count of affected files.
    // A preview can fail even when a later independent copy succeeds.
    internal static string ReviewHint(DriveStatus status)
    {
        if(status.Errors>0)return DriveText.OperationsFailed;
        return status.DeniedDataRequests>0?DriveText.ReadFailed:"";
    }
    public string Warning
    {
        get
        {
            var note=Status.LocalPreviewChecked==false?LocalDriveText.PreviewRisk:DriveCenter.Label(Status.Warning);
            var hint=ReviewHint(Status);
            var warning=string.IsNullOrWhiteSpace(note)?hint:hint==""?note:hint+" "+note;
            if(LocalCount!=LocalDrives.MaxEntries)return warning;
            return warning==""?DriveText.ItemLimit:warning+" "+DriveText.ItemLimit;
        }
    }
    public Visibility ShowWarning=>string.IsNullOrWhiteSpace(Warning)?Visibility.Collapsed:Visibility.Visible;
    public string Technical=>string.Join('\n',
        Native?DriveText.ImageSummary((Status.NativeExistingSha256!=null || Status.NativeHistoryStartXid!=null?DriveText.RetainedId:DriveText.NewId),Status.NativeVolumeId,Display.Size(Status.Capacity)):
            DriveText.VolumeId(Status.VolumeId),
        Native?DriveText.BaseWorkspace(DriveCenter.Label(DriveText.Source(Status)),DriveCenter.Label(Status.WorkspaceName!))+
            DriveText.WorkspaceProgress(Status.WorkspaceGeneration,Status.NativeGeneration):
            (Status.DeviceWorkspace is {} device?DriveText.DevicePartition(device.PartitionNumber,device.PartitionId)+
                DriveText.IndexHash(device.IndexSha256):DriveText.PartitionNumber(Status.Partition))+
            DriveText.VersionSummary(Status.Checkpoint,Status.VolumeXid)+
            (Status.FreeBytes is long n?DriveText.ContainerSpace(Display.Size(n)):""),
        DriveText.Requests(Status.Reads,Status.DeniedDataRequests,Status.Errors),
        DriveText.Startup(Status.StartedUtc.ToLocalTime(),Status.HostPid),
        DriveText.Session(Status.SessionId)+(Status.ReadOnly?"":
            DriveText.WorkspaceBytes(Display.Size(Status.BytesWritten),Display.Size(Status.WorkspaceFreeBytes??0))+
            (Status.DeviceWorkspace==null?DriveText.ImageReadOnly:DriveText.PartitionReadOnly)),
        DriveText.CacheNote);
    public string OpenAction=>DriveText.OpenLetter(Letter);
    public string Session=>Status.SessionId.ToString("D");
    public string StopLabel=>Native?DriveText.DisconnectSave:home?DriveText.DisconnectSafely:DriveText.Disconnect;
    public string StopAction=>$"{StopLabel} {Letter}";
}

public partial class DriveCenter:Window
{
    readonly ObservableCollection<DriveChoice> choices=[];
    readonly Func<CancellationToken,Task<IReadOnlyList<DriveStatus>>> list;
    readonly Func<IReadOnlyList<char>> letters;
    CancellationTokenSource? running;
    bool closing;
    string? logPath;
    bool createLog;

    internal static string Label(string text)=>string.Concat(text.EnumerateRunes().Select(r=>
        Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.LineSeparator or
            UnicodeCategory.ParagraphSeparator or UnicodeCategory.Format?" ":r.ToString()));

    internal DriveCenter(DriveChoice? current=null,char? prefer=null,bool resources=false,
        Func<CancellationToken,Task<IReadOnlyList<DriveStatus>>>? list=null,Func<IReadOnlyList<char>>? letters=null)
    {
        InitializeComponent();
        var work=SystemParameters.WorkArea;
        MinWidth=Math.Min(MinWidth,Math.Max(640,work.Width-18));
        MinHeight=Math.Min(MinHeight,Math.Max(410,work.Height-18));
        Width=Math.Clamp(work.Width-70,MinWidth,Math.Max(MinWidth,Width));
        Height=Math.Clamp(work.Height-65,MinHeight,Math.Max(MinHeight,Height));
        this.list=list??(async cancel=>await DriveController.InspectDrivesAsync(cancel).ConfigureAwait(false));
        this.letters=letters??DriveLetters.Choices;
        RecoveryContrast(SystemParameters.HighContrast);
        SourceInitialized+=(_,_)=>SystemParameters.StaticPropertyChanged+=DriveThemeChanged;
        Closed+=(_,_)=>
        {
            RecentEdits.Clear();
            SystemParameters.StaticPropertyChanged-=DriveThemeChanged;
        };
        Sources.ItemsSource=choices;
        if(current!=null)choices.Add(current);
        if(current?.Request.Demo!=true || current.Request.Checkpoint!=null)
            choices.Add(new(DriveText.DemoTitle,DriveText.DemoDescription,new(){Demo=true}));
        Streams.IsChecked=resources;
        Sources.SelectedIndex=0;
        RefreshLetters(prefer);
    }

    internal static DriveChoice Capture(Session session)
    {
        var request=DriveRequest.FromSession(session);
        var catalog=session.Catalog!;
        string from=request.Device!=null?DriveText.DiskPartition:request.Demo?DriveText.DemoShort:DriveText.OpenImageLabel;
        string name=DriveText.CurrentVolume(Label(catalog.Volume.Name),catalog.Volume.Xid);
        string hint=request.Demo?DriveText.DemoVersion:
            from+"   "+Label(session.Location)+(request.Device!=null?DriveText.ReadConsent:"");
        bool review=catalog.NeedsAttention || catalog.Stats.PathsToReview>0;
        var choice=new DriveChoice(name,hint,request,Display.Risk(catalog,false),review);
        if(request.Device is not {} target || review || request.Snapshot!=null)return choice;
        return choice with{CurrentDeviceVolume=new(target.PartitionId,request.ExpectedContainer!.Value,
            request.Checkpoint!.Value,catalog.Volume.Uuid,catalog.Volume.Xid,catalog.Volume.Name)};
    }

    internal static DriveChoice Physical(Target target)=>new(
        $"{Label(DriveText.DiskName(target))}  ·  {Display.Size(target.Size)}",
        DriveText.PartitionConsent(target.PartitionId),new(){Device=target});

    async void Initialize(object sender,RoutedEventArgs e)
    {
        string? initial=StartingLocalFile;
        StartingLocalFile=null;
        bool ready=false;
        await ReloadCore(()=>ready=true);
        if(ready && initial!=null)await OfferLocalFiles([initial]);
    }
    async void RefreshClick(object sender,RoutedEventArgs e)=>await Reload();
    void LettersOpened(object? sender,EventArgs e)=>RefreshLetters(SelectedLetter());
    void LetterSelected(object sender,SelectionChangedEventArgs e)
    {
        if(SelectedLetter()!=null)unavailableLetter=null;
        UpdateAction();
    }
    char? SelectedLetter()=>Letters.SelectedItem is string {Length:2} s?s[0]:null;
    readonly HashSet<char> unverified=[];
    int savingCount;
    void RefreshLetters(char? prefer)
    {
        var all=letters().Where(c=>!unverified.Contains(c)).Select(c=>c+":").ToArray();
        Letters.ItemsSource=all;
        int index=prefer.HasValue?Array.IndexOf(all,prefer+":"):-1;
        Letters.SelectedIndex=index>=0?index:unavailableLetter!=null || all.Length==0?-1:0;
        UpdateAction();
    }
    void SourceSelected(object sender,SelectionChangedEventArgs args)
    {
        if(Sources.SelectedItem is not DriveChoice choice)return;
        LocalChanges.IsChecked=false;
        ResetLog();
        SetupDevice.Visibility=CanUseDevice(choice)?Visibility.Visible:Visibility.Collapsed;
        LocalChanges.Visibility=choice.Request.Device==null?Visibility.Visible:Visibility.Collapsed;
        LocalChanges.IsEnabled=!choice.Review && choice.Request is {Device:null,Snapshot:null,Images.Length:<=1};
        AllowRisk.IsChecked=false;
        SourceHint.Text=choice.Hint;
        Risk.Text=choice.Warning;
        Risk.Visibility=string.IsNullOrWhiteSpace(choice.Warning)?Visibility.Collapsed:Visibility.Visible;
        AllowRisk.Visibility=choice.Review?Visibility.Visible:Visibility.Collapsed;
        ReviewSpace.IsChecked=choice.Request.CheckSpace;
        ReviewSpace.IsEnabled=!choice.Request.CheckSpace;
        UpdateAction();
    }
    void ConfirmRisk(object sender,RoutedEventArgs e)=>UpdateAction();
    void ResetLog()
    {
        ClearRecovery();
        ResetImageCheck();
        logPath=null;createLog=false;
        LocalHint.Text=DriveText.FullRead;
        LogName.Text=DriveText.SelectWorkspace;
        LogName.ToolTip=null;
        LogActions.Visibility=Visibility.Collapsed;
    }
    void ChangeMode(object sender,RoutedEventArgs e)
    {
        bool edit=LocalChanges.IsChecked==true;
        if(!edit)ResetLog();
        LocalSetup.Visibility=edit?Visibility.Visible:Visibility.Collapsed;
        Streams.IsEnabled=!edit;
        if(edit)Streams.IsChecked=false;
        bool required=(Sources.SelectedItem as DriveChoice)?.Request.CheckSpace==true;
        ReviewSpace.IsChecked=required || edit;
        ReviewSpace.IsEnabled=!required && !edit;
        Connect.Content=edit?DriveText.SelectExisting:DriveText.ReadOnlyMount;
        UpdateAction();
        if(edit)LocalSetup.BringIntoView();
    }
    void ChooseLog(object sender,RoutedEventArgs e)
    {
        if(LocalChanges.IsChecked!=true || !LocalChanges.IsEnabled || running!=null)return;
        try
        {
            bool create=sender==NewLog;
            FileDialog picker=create?new SaveFileDialog
            {
                Title=DriveText.CreateNote,CreateTestFile=false,CreatePrompt=false,OverwritePrompt=false,
                FileName=DriveText.DefaultWorkspace,AddExtension=true,DefaultExt=".apfswork"
            }:new OpenFileDialog{Title=DriveText.WorkspaceQuestion,CheckFileExists=true,Multiselect=false};
            picker.Filter=DriveText.WorkspaceFilter;
            picker.AddToRecent=false;
            picker.DereferenceLinks=false;
            if(picker.ShowDialog(this)==true)SelectLog(picker.FileName,create);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }
    internal void SelectLog(string path,bool create)
    {
        if(LocalChanges.IsChecked!=true || Sources.SelectedItem is not DriveChoice owner || owner.Review ||
            owner.Request.Device!=null || owner.Request.Snapshot!=null)throw new InvalidOperationException(DriveText.EditingUnsupported);
        if(!Path.IsPathFullyQualified(path) || !path.EndsWith(".apfswork",StringComparison.OrdinalIgnoreCase))
            throw new IOException(DriveText.ChooseLocal);
        ClearRecovery();
        if(create || createLog || !string.Equals(logPath,path,StringComparison.OrdinalIgnoreCase))ResetImageCheck();
        logPath=path;createLog=create;
        LogName.Text=(create?DriveText.NewPrefix:DriveText.OpenPrefix)+Label(Path.GetFileName(path));
        LogName.ToolTip=Label(path);
        LogActions.Visibility=create?Visibility.Collapsed:Visibility.Visible;
        RefreshImageAction();
        UpdateAction();
    }
    async void MaintenanceClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || logPath==null || createLog)return;
        string? destination=null;
        bool recover=sender==RecoverLog;
        if(sender==CompactLog || recover)
        {
            try
            {
                var picker=new SaveFileDialog
                {
                    Title=recover?DriveText.RecoverTo:DriveText.CompactTo,
                    CreateTestFile=false,CreatePrompt=false,OverwritePrompt=false,
                    FileName=recover?DriveText.RecoveryName:Path.GetFileNameWithoutExtension(logPath)+DriveText.CurrentSuffix,
                    AddExtension=true,DefaultExt=".apfswork",Filter=DriveText.WorkspaceFilter,
                    AddToRecent=false,DereferenceLinks=false
                };
                if(picker.ShowDialog(this)!=true)return;
                destination=picker.FileName;
            }
            catch(Exception ex){Say(Display.Error(ex),true);return;}
        }
        if(recover)await PreviewRecovery(destination!);
        else await MaintainSelected(destination);
    }

    internal Task MaintainSelected(string? destination)=>Run(async cancel=>
    {
        if(Sources.SelectedItem is not DriveChoice selected || selected.Review || LocalChanges.IsChecked!=true ||
            createLog || logPath is not string file)throw new IOException(DriveText.SelectExistingFirst);
        Say(DriveText.CheckingWorkspace);
        var owner=running;
        var progress=new Progress<ScanProgress>(p=>
        {
            if(owner==running && !cancel.IsCancellationRequested)
                Say($"{p.Step}  {p.Count:N0}"+(p.Total is {} total?$" / {total:N0}":""));
        });
        try
        {
            string? expected=ExpectedEdits;
            bool measure=destination==null && (expected!=null || CurrentImage()!=null);
            var result=await Task.Run(()=>destination!=null && expected!=null?
                selected.Request.RepackVerifiedWorkspace(file,destination,expected,cancel,progress):
                selected.Request.MaintainWorkspace(file,destination,cancel,progress,measureDigest:measure),cancel);
            if(destination==null && expected is {} trusted &&
                !trusted.Equals(result.WorkspaceSha256,StringComparison.OrdinalIgnoreCase))
                throw new IOException(DriveText.ReceiptMismatch);
            if(destination!=null && result.TargetSha256 is {} verified && selected.Request.Images is [string image])
                closedLogs[destination]=new(image,destination,verified);
            string note=destination!=null && result.TargetBytes is long size?
                DriveText.WorkspaceVerified(Label(Path.GetFileName(destination)),Display.Size(size)):
                result.Generation==0?DriveText.NoSavedChanges:
                DriveText.CompactedSize(Display.Size(result.SourceBytes),Display.Size(result.PackedBytes));
            if(result.WorkspaceSha256!=null)
                note+=expected==null?DriveText.OlderCopy:DriveText.MatchesReceipt;
            Say(DriveText.CommitChecked(result.Generation,result.Blocks,note)+
                (result.WorkspaceSha256==null?"":DriveText.WorkspaceHash(result.WorkspaceSha256)));
            OfferDigest(result.WorkspaceSha256);
        }
        catch(OperationCanceledException) when(destination!=null)
        {
            Say(DriveText.VerifyCanceled,true);
        }
    });
    void UpdateAction()
    {
        LetterHint.Text=unavailableLetter is {} missing?DriveText.PreviousLetter(missing):"";
        LetterHint.Visibility=unavailableLetter==null?Visibility.Collapsed:Visibility.Visible;
        CreateNative.IsEnabled=running==null && MountRuntime.Version!=null && SelectedLetter()!=null;
        ContinueNative.IsEnabled=CreateNative.IsEnabled && pendingRecovery==null;
        HomeCopy.IsEnabled=EditCopy.IsEnabled=running==null && pendingRecovery==null;
        Connect.IsEnabled=pendingRecovery==null && SelectedLetter()!=null && Sources.SelectedItem is DriveChoice selected &&
            (!selected.Review || AllowRisk.IsChecked==true) && MountRuntime.Version!=null &&
            (LocalChanges.IsChecked!=true || logPath!=null);
        Connect.ToolTip=pendingRecovery!=null?DriveText.ReviewRecovery:MountRuntime.Version==null?DriveText.WinFspMissing:SelectedLetter()==null?
            (Letters.Items.Count==0?DriveText.LettersExhausted:DriveText.SelectLetter):DriveText.MountHint;
    }
    void DriveContrast(bool high)
    {
        Brush ColorOf(string value)=>value[0]=='#'?
            new SolidColorBrush((Color)ColorConverter.ConvertFromString(value)):(Brush)FindResource(value);
        void Put(string key,string regular,Brush contrast)=>Resources[key]=high?contrast:ColorOf(regular);
        var text=SystemColors.WindowTextBrush;
        var surface=SystemColors.WindowBrush;
        Put("DrivePaper","Paper",surface);
        Put("DrivePanel","#FFFFFF",surface);
        Put("DriveRule","Rule",text);
        Put("DriveInk","Ink",text);
        Put("DriveMuted","Muted",text);
        Put("DriveAccent","Accent",high?SystemColors.HotTrackBrush:text);
        Put("DriveAmber","Amber",text);
        Put("BarFill","#152845",surface);
        Put("BarText","#FFFFFF",text);
        Put("BarSub","#C1D4EF",text);
        Put("BarAction","#284265",surface);
        Put("BarLine","#4F6A90",text);
        Put("LetterFill","#E7EFFF",SystemColors.HighlightBrush);
        Put("LetterText","#1B52BE",SystemColors.HighlightTextBrush);
        Put("ModeFill","#DAF4EC",surface);
        Put("ModeText","#106957",text);
        Put("LocalText","#265BAE",text);

        var button=new Style(typeof(Button));
        button.Setters.Add(new Setter(Control.MinHeightProperty,37d));
        button.Setters.Add(new Setter(Control.PaddingProperty,new Thickness(14,8,14,8)));
        Resources["DriveButton"]=high?button:FindResource(typeof(Button));
        Resources["DrivePrimary"]=high?button:FindResource("Primary");
        Resources["DriveFlat"]=high?button:FindResource("Flat");
        foreach(string key in new[]{"Note","H2"})
        {
            var normal=(Style)FindResource(key);
            var style=new Style(typeof(TextBlock),normal);
            style.Setters.Add(new Setter(TextBlock.ForegroundProperty,text));
            Resources["Drive"+key]=high?style:normal;
        }
        var section=(Style)FindResource("Section");
        var panel=new Style(typeof(Border),section);
        panel.Setters.Add(new Setter(Border.BackgroundProperty,surface));
        panel.Setters.Add(new Setter(Border.BorderBrushProperty,text));
        Resources["DriveSection"]=high?panel:section;
        HomeArt.Visibility=HomeBrand.Visibility=high?Visibility.Collapsed:
            Everyday?Visibility.Visible:Visibility.Collapsed;
        contrastEnabled=high;
    }

    bool contrastEnabled;

    void Say(string text,bool warning=false,int? passPercent=null)
    {
        // A percentage covers one pass. Waiting for a reply has no byte total.
        Busy.IsIndeterminate=passPercent is not (>=0 and <100);
        Busy.Value=Busy.IsIndeterminate?0:passPercent.GetValueOrDefault();
        displayedDigest=null;
        CopyDigest.Visibility=Visibility.Collapsed;
        Notice.Text=text;
        Notice.SetResourceReference(TextBlock.ForegroundProperty,warning?"DriveAmber":"DriveMuted");
    }
    async Task Run(Func<CancellationToken,Task> work,bool canCancel=true)
    {
        if(running!=null || closing)return;
        using var current=new CancellationTokenSource();
        running=current;
        ContinueNative.IsEnabled=CreateNative.IsEnabled=RefreshList.IsEnabled=Actions.IsEnabled=false;
        Busy.Visibility=Visibility.Visible;
        Cancel.Visibility=canCancel?Visibility.Visible:Visibility.Collapsed;
        Cancel.IsEnabled=canCancel;
        // A monotonic elapsed clock stays separate from the live status text.
        // Even a long final flush has no known duration or safe cancel point.
        var watch=System.Diagnostics.Stopwatch.StartNew();
        var timer=new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background,Dispatcher)
            {Interval=TimeSpan.FromSeconds(1)};
        void Tick(object? sender,EventArgs e)
        {
            if(running!=current)return;
            if(selection!=null){watch.Restart();Elapsed.Visibility=Visibility.Collapsed;return;}
            var time=watch.Elapsed;
            Elapsed.Text=time.TotalHours<1?$"{time.Minutes:00}:{time.Seconds:00}":
                $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}";
            Elapsed.Visibility=Visibility.Visible;
        }
        timer.Tick+=Tick;
        timer.Start();
        try{await work(current.Token);}
        catch(OperationCanceledException){Say(Everyday?DriveText.ActionCanceled:DriveText.RefreshAfterCancel);}
        catch(Exception ex)
        {
            // Closing the manager must not hide a device or release warning.
            closing=false;
            Say(Display.Error(ex),true);
        }
        finally
        {
            timer.Stop();
            timer.Tick-=Tick;
            Elapsed.Visibility=Visibility.Collapsed;
            Elapsed.Text="";
            running=null;
            RefreshList.IsEnabled=Actions.IsEnabled=true;
            Busy.Visibility=Cancel.Visibility=Visibility.Collapsed;
            RefreshLetters(SelectedLetter());
            if(closing)_=Dispatcher.BeginInvoke(Close);
        }
    }

    internal Task Reload()=>ReloadCore(null);
    Task ReloadCore(Action? ready)=>Run(async cancel=>
    {
        Say(Everyday?DriveText.CheckingDrives:DriveText.CheckingWorkers);
        await Populate(cancel);
        if(MountRuntime.Version==null)Say(DriveText.WinFspInstall,true);
        else if(savingCount>0 && savingCount==unverified.Count)Say(DriveText.SavingHint);
        else if(unverified.Count>0)Say(DriveText.RetryUnverified,true);
        else if(Cards.Items.Cast<DriveCard>().Any(c=>DriveCard.ReviewHint(c.Status)!=""))
            Say(Everyday && ExploreFiles.IsVisible?DriveText.VerifiedCopyNote:
                DriveText.KeepOriginals,true);
        else if(Letters.Items.Count==0)Say(DriveText.FreeLetterNeeded,true);
        else Say(Everyday?DriveText.Ready:DriveText.ActivityHint);
        if(!cancel.IsCancellationRequested)ready?.Invoke();
    });

    async Task Populate(CancellationToken cancel)
    {
        var volumes=await Task.Run(()=>list(cancel),cancel);
        ShowInventory(volumes,(volumes as DriveInventory)?.Issues??[]);
    }

    internal void ShowInventory(IReadOnlyList<DriveStatus> volumes,IReadOnlyList<DriveIssue> issues)
    {
        unverified.Clear();
        unverified.UnionWith(issues.Select(s=>s.Letter));
        var saving=issues.Where(s=>s.Saving).Select(s=>s.Letter).Distinct().Order().ToArray();
        savingCount=saving.Length;
        static string Names(IEnumerable<char> values)=>string.Join(UiLanguage.English?", ":"、",values.Select(c=>c+":"));
        var messages=new List<string>();
        if(savingCount>0)messages.Add(Names(saving)+(Everyday?DriveText.SavingSuffix:DriveText.CheckpointSavingSuffix));
        if(unverified.Count>savingCount)messages.Add(Names(unverified.Except(saving).Order())+DriveText.UnknownStateSuffix);
        InventoryWarning.Text=string.Join(" ",messages);
        InventoryWarning.Visibility=issues.Count==0?Visibility.Collapsed:Visibility.Visible;
        RecentEdits.Observe(volumes);
        RenderCards(volumes);
        foreach(var id in homeSessions.Keys.Where(id=>!unverified.Contains(homeSessions[id].Expected.Letter) &&
            volumes.All(v=>v.SessionId!=id)).ToArray())homeSessions.Remove(id);
        RefreshStamp.Text=DriveText.Updated(DateTime.Now);
    }

    async void DetectClick(object sender,RoutedEventArgs e)=>await Run(async cancel=>
    {
        Say(DriveText.FindingPartitions);
        foreach(var old in choices.Where(i=>i.Request.Device!=null).ToArray())choices.Remove(old);
        if(Sources.SelectedIndex<0)Sources.SelectedIndex=0;
        var scan=await Task.Run(()=>Discovery.Inspect(cancel),cancel);
        var eligible=scan.Targets.Where(d=>!d.Ambiguous(scan.Targets) && d.HasHardwareToken).Select(Physical).ToArray();
        foreach(var item in eligible)choices.Add(item);
        if(eligible.Length>0)Sources.SelectedItem=eligible[0];
        int omitted=scan.Targets.Count+scan.Skipped.Count-eligible.Length;
        Say(DriveText.FoundPartitions(eligible.Length)+
            (omitted>0?DriveText.SkippedPartitions(omitted):"")+
            (eligible.Length>1?DriveText.SelectPartition:""),eligible.Length==0 || omitted!=0);
    });

    void PickClick(object sender,RoutedEventArgs e)
    {
        try
        {
            var picker=ImagePicker();
            if(picker.ShowDialog(this)!=true)return;
            AddImage(picker.FileName);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }
    internal void AddImage(string file)
    {
        ShowHome(false);
        var choice=new DriveChoice(DriveText.ImagePrefix+Label(Path.GetFileName(file)),Label(file),new(){Images=[file]});
        choices.Add(choice);
        Sources.SelectedItem=choice;
        Say(DriveText.MultipleVolumes);
    }

    async void ConnectClick(object sender,RoutedEventArgs e)=>await ConnectSelected();

    internal Task ConnectSelected()=>Run(async cancel=>
    {
        if(pendingRecovery!=null || Sources.SelectedItem is not DriveChoice selected || SelectedLetter() is not char c ||
            selected.Review && AllowRisk.IsChecked!=true)return;
        var plan=PlanConnection(c);
        Say(DriveText.PreparingDrive(c));
        var owner=running;
        var progress=new Progress<string>(p=>{if(owner==running && !cancel.IsCancellationRequested)Say(p);});
        var drive=await Task.Run(()=>plan.Start(cancel,progress),cancel);
        string outcome=drive.ReadOnly?DriveText.Connected(drive.Letter):
            DriveText.WorkspaceConnected(drive.Letter,Label(drive.WorkspaceName??""));
        if(plan.Request.Workspace is {} file)
        {
            StartedImage(drive,plan);
            if(ReferenceEquals(selected,Sources.SelectedItem) && logPath==file)SelectLog(file,false);
        }
        try
        {
            await Populate(CancellationToken.None);
            if(Cards.Items.OfType<DriveCard>().FirstOrDefault(x=>x.Status.SessionId==drive.SessionId) is not {} card)
                throw new IOException(DriveText.SessionUnconfirmed);
            Cards.UpdateLayout();
            (Cards.ItemContainerGenerator.ContainerFromItem(card) as FrameworkElement)?.BringIntoView();
            Say(outcome);
        }
        catch(Exception ex){Say(DriveText.ConnectedRefreshFailed(drive.Letter)+Display.Error(ex),true);}
    });

    async void BrowseClick(object sender,RoutedEventArgs e)
    {
        if(sender is not Button{DataContext:DriveCard card})return;
        await Run(cancel=>RevealChecked(card.Status,cancel));
    }
    async void DetachClick(object sender,RoutedEventArgs e)
    {
        if(sender is Button{DataContext:DriveCard card})await Detach(card.Status);
    }
    internal Task WatchDisconnect(char letter,Func<IProgress<NativeSaveStep>,Task<DriveStatus>> disconnect,
        Func<DriveStatus,Task> complete)=>Run(async _=>
    {
        Say(DriveText.CheckingOpenFiles(letter));
        var owner=running;
        bool pending=true;
        var progress=new Progress<NativeSaveStep>(step=>
        {
            // A queued dispatcher update can arrive after the final reply
            // or a refusal. Never replace the result with an earlier phase.
            if(pending && running==owner)Say(DriveText.SavingImage(letter,step));
        });
        DriveStatus result;
        try{result=await disconnect(progress);}
        finally{pending=false;}
        await complete(result);
    },false);

    internal Task Detach(DriveStatus drive)=>WatchDisconnect(drive.Letter,
        p=>DriveController.DetachWithProgressAsync(drive,p),async ended=>
    {
        var (captured,stored)=await EndImageSession(ended);
        bool measured=NativeImages.HasImageWorkspaceReceipt(ended);
        if(measured && ended.NativeExistingSha256==null)RememberImageLog(ended);
        if(ended.NativeTargetName!=null)
        {
            RememberPublication(ended);
            RememberNative(ended);
            if(measured && ended.NativeExistingSha256!=null)RememberImageLog(ended);
        }
        string message=DriveText.Disconnected(drive.Letter)+(drive.SourceKind=="device"?DriveText.EjectHint:"");
        if(ended.NativeTargetName is {} target)
            message+=DriveText.SavedCheckpoint(Label(target),ended.NativeXid)+
                (ended.NativeExistingSha256!=null?DriveText.CopyKeep:
                    ended.NativeHistoryStartXid!=null?DriveText.NeverMountBoth:DriveText.KeepBaseAndLog)+
                (ended.NativeHistoryKey!=null?DriveText.SaveKey:"")+
                (ended.NativeDiskSha256 is {} whole?DriveText.ImageHash(whole):$"\nSHA-256  {ended.NativeSha256}");
        else if(ended.DeviceWorkspace!=null)
        {
            string sha=RecordDeviceEnd(ended);
            message+=DriveText.DeviceWorkspaceVerified(sha);
        }
        else if(measured)message+=(captured?DriveText.RecordedHash:DriveText.SeparateHash)+
            DriveText.JournalDigest(ended.WorkspaceSha256);
        if(Everyday)
        {
            EndHomeSelection();
            if(ended.NativeTargetName is {} saved && ended.NativeSha256!=null)
            {
                message=DriveText.ImageSaved(drive.Letter,Label(saved))+
                    (ended.NativeExistingSha256!=null?DriveText.OpenOneVersion:
                        (ended.NativeHistoryStartXid!=null?DriveText.OpenOneVersion:"")+
                        (ended.NativeXid>=2?DriveText.SaveBeforeEditing:DriveText.OpenImageNote));
            }
            else if(ended.DeviceWorkspace!=null)
                message=DriveText.DeviceEditsSaved(drive.Letter);
            else if(measured)
                message=DriveText.LocalEditsSaved(drive.Letter);
        }
        message=CheckOutcome(WithReadReminder(ended,message),stored);
        try{await Populate(CancellationToken.None);Say(message,stored==false || DriveCard.ReviewHint(ended)!="");}
        catch(Exception ex){Say(message+DriveText.RefreshOthersFailed+Display.Error(ex),true);}
        OfferDigest(ended.NativeDiskSha256??ended.NativeSha256??(measured || ended.DeviceWorkspace!=null?ended.WorkspaceSha256:null));
    });

    internal static string WithReadReminder(DriveStatus status,string outcome)
    {
        string hint=DriveCard.ReviewHint(status);
        if(hint=="")return outcome;
        string prefix=status.Letter+": ";
        // Keep the warning visible before a long path or the advanced digest.
        return outcome.StartsWith(prefix,StringComparison.Ordinal)?
            prefix+hint+" "+outcome[prefix.Length..]:prefix+hint+" "+outcome;
    }

    void OfferDigest(string? digest)
    {
        if(digest is not {Length:64} || !digest.All(char.IsAsciiHexDigit) ||
            !Notice.Text.Contains(digest,StringComparison.Ordinal))return;
        displayedDigest=digest;
        CopyDigest.Content=DriveText.CopyDigest;
        CopyDigest.Visibility=Visibility.Visible;
    }

    void CancelClick(object sender,RoutedEventArgs e)
    {
        Cancel.IsEnabled=false;
        Say(DriveText.Stopping);
        running?.Cancel();
    }
    void BeforeClose(object? sender,CancelEventArgs e)
    {
        if(running==null)
        {
            if(ShouldReviewReceipts())e.Cancel=true;
            return;
        }
        e.Cancel=true;
        closing=true;
        if(Cancel.IsEnabled)CancelClick(this,new());
    }
    async void Shortcuts(object sender,KeyEventArgs e)
    {
        if(ReviewingReceipts)
        {
            if(e.Key==Key.Escape){e.Handled=true;ExitBackClick(this,new());}
            if(e.Key==Key.F5)e.Handled=true;
            return;
        }
        if(e.Key==Key.F5){e.Handled=true;await Reload();}
        if(e.Key!=Key.Escape || Sources.IsDropDownOpen || Letters.IsDropDownOpen)return;
        e.Handled=true;
        if(running==null && RecoveryPane.Visibility==Visibility.Visible)RecoveryDismiss(this,e);
        else if(running==null)Close();
        else if(Cancel.IsEnabled)CancelClick(this,new());
    }
}

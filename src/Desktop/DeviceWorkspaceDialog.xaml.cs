using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Apfs.Core;
using Apfs.Device;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

// No enumeration or elevation until the user explicitly asks to read the
// selected partition. The offscreen checks supply memory-only operations.
internal sealed record DeviceDialogOperations(long IndexBytes,
    Func<CancellationToken,IProgress<ScanProgress>,Task<IReadOnlyList<DeviceVolume>>> Volumes,
    Func<DeviceVolume,string,CancellationToken,IProgress<ScanProgress>,Task<PartitionIndexReceipt>> Capture,
    Func<DeviceRecoveryRequest,DeviceVolume,CancellationToken,IProgress<ScanProgress>,Task<WorkspaceRecoveryResult>> Preview,
    Func<DeviceRecoveryRequest,DeviceVolume,CancellationToken,IProgress<ScanProgress>,Task<WorkspaceRecoveryResult>> Recover)
{
    internal Action<DeviceVolume,string>? PreviewNew {get;init;}
    internal DeviceHistoryOperations? History {get;init;}
    internal static DeviceDialogOperations For(Target target)
    {
        var service=new DeviceWorkspaces(target);
        return new(service.IndexBytes,service.VolumesAsync,(v,path,c,p)=>service.CaptureAsync(v,path,null,c,p),
            service.PreviewAsync,service.RecoverAsync)
        {
            PreviewNew=service.PreviewNewPair,
            History=new(service.PreviewEarlierAsync,service.SaveEarlierAsync)
        };
    }
}

internal sealed record DeviceReceipt(string Kind,string FileName,Guid Volume,ulong Checkpoint,string Sha256,
    DeviceWorkspaceReceipt? Pair=null)
{
    public DateTimeOffset Created {get;}=DateTimeOffset.Now;
    public string Label=>SetupText.VolumeHeading(Created,Kind,DriveCenter.Label(FileName),Checkpoint);
    public override string ToString()=>Label;
}

public partial class DeviceWorkspaceDialog:Window
{
    enum Mode { Index,Create,Reopen,Review }
    sealed record Choice(DeviceVolume Volume,string? Caption=null)
    {
        public string Label=>Caption??SetupText.VolumeVersion(DriveCenter.Label(Volume.Name),Volume.VolumeXid);
        public string Hint=>$"{Label}\n{Volume.VolumeId:D}";
        public override string ToString()=>Label;
    }

    readonly Target device;
    readonly char? letter;
    readonly DeviceDialogOperations ops;
    readonly Action<DeviceReceipt> remember;
    bool initialized,changing,closed,closeAfter;
    CancellationTokenSource? busy;
    Mode Operation=>guided?(GuideMode.SelectedIndex==1?Mode.Reopen:prepared!=null?Mode.Create:Mode.Index):
        (Mode)ActionMode.SelectedIndex;
    bool Paired=>Operation==Mode.Reopen && (guided || UsePair.IsChecked==true);
    DeviceVolume? Selected=>(Volumes.SelectedItem as Choice)?.Volume;
    internal DriveRequest? Request {get;private set;}
    internal bool Running=>busy!=null;

    internal DeviceWorkspaceDialog(Target device,char? letter,DeviceVolume? current,Action<DeviceReceipt> remember,
        DeviceDialogOperations? operations=null,bool guided=false,RecentDeviceEdits? recent=null)
    {
        this.guided=guided;
        this.recent=guided?recent:null;
        this.device=device;
        this.letter=letter;
        this.remember=remember;
        ops=operations??DeviceDialogOperations.For(device);
        InitializeComponent();
        var area=SystemParameters.WorkArea;
        MinWidth=Math.Min(MinWidth,Math.Max(420,area.Width-20));
        MinHeight=Math.Min(MinHeight,Math.Max(320,area.Height-20));
        Width=Math.Clamp(area.Width-48,MinWidth,Math.Max(MinWidth,Width));
        Height=Math.Clamp(area.Height-55,MinHeight,Math.Max(MinHeight,Height));
        Source.Text=$"{DriveCenter.Label(DriveText.DiskName(device))}  ·  {Display.Size(device.Size)}";
        Source.ToolTip=Source.Text;
        Partition.Text=SetupText.PartitionId(device.PartitionId);
        ActionMode.SelectedIndex=0;
        if(guided)SetupGuide();
        if(current!=null && current.PartitionId==device.PartitionId)
            SetVolumes([current]);
        initialized=true;
        ApplyContrast(SystemParameters.HighContrast);
        SourceInitialized+=(_,_)=>SystemParameters.StaticPropertyChanged+=SystemChanged;
        Closed+=(_,_)=>{closed=true;SystemParameters.StaticPropertyChanged-=SystemChanged;};
        Loaded+=(_,_)=>{if(Selected==null)ReadVolumes.Focus();else ActionMode.Focus();};
        Refresh();
    }

    void SystemChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName==nameof(SystemParameters.HighContrast) && !closed)ApplyContrast(SystemParameters.HighContrast);
    }

    internal void ApplyContrast(bool high)
    {
        foreach(string key in new[]{"Ink","Muted","Amber","Accent","Rule","Paper"})
        {
            if(high)Resources[key]=key=="Paper"?SystemColors.WindowBrush:SystemColors.WindowTextBrush;
            else Resources.Remove(key);
        }
        Resources["Sheet"]=high?SystemColors.WindowBrush:Brushes.White;
        Resources["IconTile"]=high?SystemColors.WindowBrush:new SolidColorBrush(Color.FromRgb(227,237,255));
        foreach(var control in new Control[]{ReadVolumes,Volumes,ActionMode,GuideMode,UseRecent,Versions,OtherIndex,IndexFile,PickIndexFile,IndexDigest,
            UsePair,PickCode,PasteCode,DeviceCode,LogFile,PickLogFile,LogDigest,Destination,PickDestination,Acknowledge,Receipt,Copy,Use,Apply,Back})
        {
            if(high)control.Style=new Style(control.GetType());
            else if(control==Apply)control.Style=(Style)FindResource("Primary");
            else control.ClearValue(StyleProperty);
        }
        foreach(var combo in new[]{Volumes,ActionMode,GuideMode})
            combo.ItemContainerStyle=high?new Style(typeof(ComboBoxItem)):null;
    }

    void SetVolumes(IReadOnlyList<DeviceVolume> values)
    {
        if(values.Any(v=>v.PartitionId!=device.PartitionId || v.VolumeId==Guid.Empty) ||
            values.DistinctBy(v=>v.VolumeId).Count()!=values.Count)
            throw new IOException(SetupText.IncorrectList);
        Volumes.ItemsSource=values.Select((v,i)=>new Choice(v,guided?VolumeLabel(v,i,values):null)).ToArray();
        Volumes.SelectedIndex=values.Count==1?0:-1;
    }

    void SelectVolume(object sender,SelectionChangedEventArgs e)
    {
        if(!initialized || changing)return;
        Change(()=>{IndexFile.Clear();IndexDigest.Clear();LogFile.Clear();LogDigest.Clear();Destination.Clear();});
    }

    void SelectMode(object sender,SelectionChangedEventArgs e)
    {
        if(!initialized || changing)return;
        Change(()=>
        {
            if(Operation==Mode.Index || e.RemovedItems.Contains(ActionMode.Items[0]))
            {
                IndexFile.Clear();
                IndexDigest.Clear();
            }
            if(Operation is Mode.Index or Mode.Create || e.RemovedItems.Contains(ActionMode.Items[1]))LogFile.Clear();
            LogDigest.Clear();
            Destination.Clear();
        });
    }

    void Edit(object sender,TextChangedEventArgs e)
    {
        if(!initialized || changing)return;
        Change(()=>
        {
            if(sender==IndexFile)IndexDigest.Clear();
            if(sender==IndexFile || sender==LogFile || sender==IndexDigest)LogDigest.Clear();
        },sender==DeviceCode);
    }

    void PairMode(object sender,RoutedEventArgs e)
    {
        if(!initialized || changing || closed || Running)return;
        Change(()=>{IndexDigest.Clear();LogDigest.Clear();});
    }

    void Change(Action change,bool keepCode=false,bool keepIndex=false)
    {
        editVersion++;
        changing=true;
        try
        {
            loadedName=null;
            fromWindow=null;
            prepared=null;
            chosenCopy=null;
            if(!keepIndex)alternateIndex=null;
            ResetResult();
            Acknowledge.IsChecked=false;
            if(!keepCode)DeviceCode.Clear();
            if(Operation!=Mode.Reopen)UsePair.IsChecked=false;
            change();
        }
        finally{changing=false;}
        Refresh();
    }

    void Consent(object sender,RoutedEventArgs e)
    {
        if(initialized && !changing && !Running)Refresh();
    }

    void BrowseClick(object sender,RoutedEventArgs e)
    {
        if(Running || closed)return;
        bool index=sender==PickIndexFile,copy=sender==PickDestination;
        var box=index?IndexFile:copy?Destination:LogFile;
        bool save=index?Operation==Mode.Index:copy || Operation==Mode.Create || guided && Operation==Mode.Index;
        string ext=index?".apfsidx":".apfswork";
        try
        {
            FileDialog picker=save?new SaveFileDialog
            {
                CreateTestFile=false,CreatePrompt=false,OverwritePrompt=false,AddExtension=true,
                FileName=(index?SetupText.PartitionIndex:copy?SetupText.RecoveryCopy:SetupText.LocalChanges)+ext
            }:new OpenFileDialog{Multiselect=false,CheckFileExists=true};
            picker.Title=save?SetupText.NewFilename:index?SetupText.SelectIndex:SetupText.SelectWorkspace;
            picker.DereferenceLinks=false;
            picker.AddToRecent=false;
            picker.DefaultExt=ext;
            picker.Filter=(index?SetupText.IndexFilter:SetupText.WorkspaceFilter)+ext;
            if(picker.ShowDialog(this)==true)box.Text=picker.FileName;
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    void Say(string text,bool warning=false)
    {
        Message.SetResourceReference(TextBlock.ForegroundProperty,warning?"Amber":"Muted");
        Message.Text=DriveCenter.Label(text);
    }

    DeviceRecoveryRequest Recovery(DeviceVolume volume)=>new(volume.VolumeId,IndexFile.Text,
        IndexDigest.Text,LogFile.Text,Destination.Text.Length==0?null:Destination.Text);

    DriveRequest Attachment(DeviceVolume volume)
    {
        if(letter==null)throw new ArgumentException(SetupText.NeedsLetter);
        if(Paired)
        {
            var receipt=DeviceWorkspaceReceipt.Parse(DeviceCode.Text);
            if(!receipt.Matches(device,volume))
                throw new ArgumentException(SetupText.WrongReceipt);
            return receipt.Reopen(device,volume.VolumeId,letter.Value,IndexFile.Text,LogFile.Text);
        }
        return volume.Attach(device,letter.Value,IndexFile.Text,IndexDigest.Text,LogFile.Text,
            Operation==Mode.Create,Operation==Mode.Create?null:LogDigest.Text);
    }

    void Refresh()
    {
        if(!initialized || changing || closed)return;
        Versions.Visibility=Visibility.Collapsed;
        if(guided){RefreshGuide();return;}
        bool index=Operation==Mode.Index,create=Operation==Mode.Create,review=Operation==Mode.Review;
        bool publishing=preview is {Result.Generation:>0,Source.Destination:not null};
        bool ready=Selected!=null;
        IndexFileField.IsEnabled=LogFileField.IsEnabled=IndexDigestField.IsEnabled=LogDigestField.IsEnabled=
            DestinationField.IsEnabled=ready;
        Acknowledge.IsEnabled=ready && !completed;
        IndexFileCaption.Text=index?SetupText.NewIndexPath:SetupText.VerifiedIndex;
        PickIndexFile.Content=index?SetupText.SaveLocation:SetupText.ChooseIndex;
        LogFileCaption.Text=create?SetupText.NewWorkspacePath:SetupText.ExistingWorkspace;
        PickLogFile.Content=create?SetupText.SaveLocation:SetupText.SelectFile;
        UsePair.Visibility=Operation==Mode.Reopen?Visibility.Visible:Visibility.Collapsed;
        UsePair.IsEnabled=ready;
        DeviceCodeField.Visibility=Paired?Visibility.Visible:Visibility.Collapsed;
        CodeBox.Visibility=loadedName==null?Visibility.Visible:Visibility.Collapsed;
        CodeLoaded.Visibility=loadedName!=null?Visibility.Visible:Visibility.Collapsed;
        CodeLabel.Text=loadedName==null?"":SetupText.Selected+DriveCenter.Label(loadedName);
        DeviceCodeField.IsEnabled=ready && IndexFile.Text.Length>0 && LogFile.Text.Length>0;
        LogFileField.Visibility=index?Visibility.Collapsed:Visibility.Visible;
        IndexDigestField.Visibility=index || Paired?Visibility.Collapsed:Visibility.Visible;
        LogDigestField.Visibility=Operation==Mode.Reopen && !Paired?Visibility.Visible:Visibility.Collapsed;
        DestinationField.Visibility=review?Visibility.Visible:Visibility.Collapsed;
        DestinationCaption.Text=SetupText.RecoveryPath;
        Volumes.IsEnabled=Volumes.Items.Count>0;
        VolumeDetails.Text=Selected is {} v?SetupText.VolumeCheckpoint(v.VolumeId,v.Checkpoint):
            Volumes.Items.Count==0?SetupText.LoadVolumesHint:SetupText.ManyVolumes;
        Instructions.Text=Operation switch
        {
            Mode.Index=>SetupText.TwoPasses(Display.Size(device.Size),Display.Size(2m*device.Size),Display.Size(ops.IndexBytes))+
                SetupText.LargeWarning,
            Mode.Create=>SetupText.EditsLocal,
            Mode.Reopen when Paired=>SetupText.ReceiptPrompt,
            Mode.Reopen=>SetupText.SeparateDigests,
            _=>SetupText.RecoveryLimits
        };
        Acknowledge.Visibility=review && !publishing?Visibility.Collapsed:Visibility.Visible;
        ConsentText.Text=index?SetupText.IndexConsent:
            review?SetupText.RecoveryConsent:
            SetupText.LocalConsent;
        Apply.Content=Operation switch
        {
            Mode.Index=>SetupText.BuildIndex,
            Mode.Review=>publishing?SetupText.SaveRecovered:SetupText.PreviewOnly,
            _=>letter==null?SetupText.SelectExisting:SetupText.MountAt(letter)
        };
        Apply.IsEnabled=false;
        if(Running)return;
        if(completed)
        {
            Say(SetupText.SaveDigest);
            return;
        }
        if(!ready)
        {
            Say(Volumes.Items.Count==0?SetupText.VolumeScope:SetupText.ConfirmVersion);
            return;
        }
        try
        {
            if(!CanProceed())return;
            OfferVersions();
            if(Acknowledge.Visibility==Visibility.Visible && Acknowledge.IsChecked!=true)
            {
                Say(Paired?SetupText.MatchesVolume:SetupText.ConfirmAction);
                return;
            }
            Apply.IsEnabled=true;
            Say(review && !publishing?SetupText.PreviewScope:Operation==Mode.Reopen?
                SetupText.MountedEdits:SetupText.AccessRequest);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    bool CanProceed()
    {
        var volume=Selected??throw new ArgumentException(SetupText.PickVolume);
        if(IndexFile.Text.Length==0)
        {
            Say(Operation==Mode.Index?SetupText.NewIndexRequired:SetupText.ExistingIndexRequired);
            return false;
        }
        Session.ValidatePartitionIndexRequest(volume.VolumeId,IndexFile.Text);
        if(Operation==Mode.Index)return true;
        if(!Paired && IndexDigest.Text.Length==0){Say(SetupText.IndexHashRequired);return false;}
        if(LogFile.Text.Length==0){Say(SetupText.WorkspaceRequired);return false;}
        if(Operation==Mode.Review)
        {
            var current=Recovery(volume);
            current.Validate(false);
            if(preview==null)return true;
            if(preview.Source!=current || preview.Volume!=volume)throw new IOException(SetupText.RefreshPreview);
            if(preview.Result.Generation==0){Say(SetupText.NoCommits);return false;}
            if(current.Destination==null){Say(SetupText.CheckFinished);return false;}
            (current with{ExpectedWorkspace=preview.Result.SourceSha256}).Validate(true);
            return true;
        }
        if(Paired && DeviceCode.Text.Length==0){Say(SetupText.DeviceReceiptRequired);return false;}
        if(!Paired && Operation==Mode.Reopen && LogDigest.Text.Length==0){Say(SetupText.LogHashRequired);return false;}
        _=Attachment(volume);
        return true;
    }
}

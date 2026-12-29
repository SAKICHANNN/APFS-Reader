using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Apfs.Reader;

namespace Apfs.Desktop;

// The guided route offers only an independent local edit or its reopening.
// Its UI never receives a physical write path, a recovery target or a hash
// entered by hand. The normal service and worker still verify all identities.
public partial class DeviceWorkspaceDialog
{
    readonly bool guided;
    readonly RecentDeviceEdits? recent;
    DeviceWorkspaceReceipt? fromWindow;

    bool CanResumeHere()=>guided && !Running && !closed && letter!=null && prepared==null &&
        GuideMode.SelectedIndex is 0 or 1 && LogFile.Text.Length==0 && Selected is {} volume &&
        recent?.Recall(device,volume,out _,out _)!=null;

    void UseRecentClick(object sender,RoutedEventArgs e)
    {
        if(!CanResumeHere() || Selected is not {} volume || recent==null ||
            recent.Recall(device,volume,out var path,out var index) is not {} receipt)return;
        Change(()=>
        {
            GuideMode.SelectedIndex=1;
            LogFile.Text=path;
            if(index!=DeviceWorkspaces.CompanionIndex(volume.VolumeId,path))alternateIndex=index;
            DeviceCode.Text=receipt.Encode();
            fromWindow=receipt;
        });
        LogFile.Focus();
        long selected=editVersion;
        _=Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,new Action(()=>
        {
            if(!closed && !Running && editVersion==selected && fromWindow==receipt)
                Acknowledge.BringIntoView(new Rect(0,0,Acknowledge.ActualWidth,Acknowledge.ActualHeight+12));
        }));
    }

    sealed record Prepared(DeviceVolume Volume,string Index,string Log,string Digest,long Revision);
    Prepared? prepared;

    void SetupGuide()
    {
        Title=Heading.Text=SetupText.EditLocally;
        string title=DriveCenter.Label(device.Model).Trim();
        Source.Text=(title.Length>0?title:SetupText.MacDisk)+"  ·  "+Display.Size(device.Size)+
            (device.WindowsDriveLetter is char c?SetupText.LetterSuffix(c):"");
        Intro.Text=SetupText.LocalScope;
        Partition.Visibility=ActionMode.Visibility=IndexFileField.Visibility=IndexDigestField.Visibility=
            LogDigestField.Visibility=DestinationField.Visibility=UsePair.Visibility=Visibility.Collapsed;
        ReadVolumes.Content=SetupText.ReadDisk;
        AutomationProperties.SetName(ReadVolumes,SetupText.ReadDiskHint);
        ModeCaption.Text=SetupText.EditMode;
        VolumeCaption.Text=SetupText.TargetDisk;
        GuideMode.Visibility=Visibility.Visible;
        GuideMode.SelectedIndex=0;
        CodeBox.Visibility=PasteCode.Visibility=Visibility.Collapsed;
        GuideFiles.Visibility=Visibility.Visible;
        DeviceCode.IsReadOnly=true;
        AutomationProperties.SetName(LogFile,SetupText.ChangeFile);
    }

    static string VolumeLabel(DeviceVolume item,int index,IReadOnlyList<DeviceVolume> values)
    {
        static string Name(DeviceVolume v)=>DriveCenter.Label(v.Name).Trim() is {Length:>0} n?n:SetupText.Untitled;
        string name=Name(item);
        bool SameName(DeviceVolume v)=>string.Equals(Name(v),name,StringComparison.OrdinalIgnoreCase);
        if(!values.Any(v=>v.VolumeId!=item.VolumeId && SameName(v)))return name;
        string counts=item.Files is ulong files && item.Folders is ulong dirs?
            SetupText.Counts(files,dirs):"";
        bool tie=values.Any(v=>v.VolumeId!=item.VolumeId && SameName(v) &&
            (counts.Length==0 || v.Files==item.Files && v.Folders==item.Folders));
        return (tie?SetupText.Item(index+1):"")+name+counts;
    }

    void GuideChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!initialized || !guided || changing || closed)return;
        Change(()=>{IndexFile.Clear();IndexDigest.Clear();LogFile.Clear();LogDigest.Clear();});
    }

    void RefreshGuide()
    {
        var v=Selected;
        bool ready=v!=null,again=Operation==Mode.Reopen;
        GuideMode.IsEnabled=letter!=null;
        Volumes.IsEnabled=Volumes.Items.Count>0;
        VolumeDetails.Text=!ready?Volumes.Items.Count==0?
            SetupText.FirstRead:
            SetupText.Identify:SetupText.ExplorerLetter(letter);
        LogFileField.IsEnabled=ready;
        LogFileCaption.Text=chosenCopy!=null?HistoryText.SavedAt:again?SetupText.PreviousChanges:SetupText.SaveChanges;
        PickLogFile.Content=again?SetupText.SelectFile:SetupText.PickLocation;
        DeviceCodeField.Visibility=again && chosenCopy==null?Visibility.Visible:Visibility.Collapsed;
        DeviceCodeField.IsEnabled=ready && LogFile.Text.Length>0;
        UseRecent.Visibility=CanResumeHere()?Visibility.Visible:Visibility.Collapsed;
        CodeLoaded.Visibility=loadedName!=null || fromWindow!=null?Visibility.Visible:Visibility.Collapsed;
        CodeLabel.Text=fromWindow!=null?SetupText.RecentReceipt:
            loadedName==null?"":SetupText.Selected+DriveCenter.Label(loadedName);
        Acknowledge.Visibility=Visibility.Visible;
        Acknowledge.IsEnabled=false;
        Apply.IsEnabled=false;
        Instructions.Text=chosenCopy!=null?HistoryText.ConfirmCopy:fromWindow!=null?SetupText.ReviewRecent:again?
            SetupText.Reconnect:
            prepared!=null?SetupText.TwoReadsMatch:
            SetupText.FullRead(Display.Size(device.Size),Display.Size(2m*device.Size))+
            SetupText.SpaceNeeded(Display.Size(ops.IndexBytes));
        ConsentText.Text=again || prepared!=null?
            SetupText.KeepDevice:
            SetupText.ReadConsent;
        AutomationProperties.SetName(Acknowledge,ConsentText.Text);
        Apply.Content=again || prepared!=null?SetupText.OpenEdit:SetupText.CheckDisk;
        OtherIndex.Visibility=Visibility.Collapsed;
        GuideFiles.ToolTip=null;
        GuideFiles.Text=again?SetupText.KeepNearby:
            SetupText.OtherDrive;
        string index="";
        string? error=null;
        if(v!=null && LogFile.Text.Length>0)
        {
            try
            {
                index=chosenCopy?.Source.PartitionIndex??GuideIndex(v);
                bool showPath=alternateIndex!=null || chosenCopy!=null;
                GuideFiles.Text=(again?SetupText.AlsoVerify:SetupText.Companion)+
                    DriveCenter.Label(showPath?index:Path.GetFileName(index));
                GuideFiles.ToolTip=DriveCenter.Label(index);
                if(again && chosenCopy==null && fromWindow==null)
                    OtherIndex.Visibility=Visibility.Visible;
            }
            catch(Exception ex){error=Display.Error(ex);}
        }
        changing=true;
        try{IndexFile.Text=index;}
        finally{changing=false;}
        if(Running)return;
        if(letter==null){Say(SetupText.NoFreeLetters,true);return;}
        if(!ready){Say(SetupText.ReadBeforeFiles);return;}
        if(GuideMode.SelectedIndex is not (0 or 1)){Say(SetupText.SelectMode);return;}
        if(error!=null){Say(error,true);return;}
        if(index.Length==0)
        {
            Say(CanResumeHere()?SetupText.RecentChoice(again):again?SetupText.SelectChanges:SetupText.SelectLocation);
            return;
        }
        if(again && chosenCopy==null && loadedName==null && fromWindow==null){Say(SetupText.SelectDeviceReceipt);return;}
        if(again || prepared!=null)
        {
            try{_=GuideRequest(v!);}
            catch(Exception ex){Say(Display.Error(ex),true);return;}
        }
        OfferVersions();
        Acknowledge.IsEnabled=true;
        Apply.IsEnabled=Acknowledge.IsChecked==true;
        Say(Apply.IsEnabled?again || prepared!=null?SetupText.ReadOnlyDevice:
            SetupText.CheckWhenReady:SetupText.ConfirmDevice);
    }

    DriveRequest GuideRequest(DeviceVolume volume)
    {
        if(!guided || letter is not char drive || GuideMode.SelectedIndex is not (0 or 1))
            throw new IOException(SetupText.DeviceChanged);
        if(chosenCopy!=null)return CheckChosenCopy(volume,drive,chosenCopy);
        if(GuideIndex(volume)!=IndexFile.Text)
            throw new IOException(SetupText.DeviceChanged);
        if(GuideMode.SelectedIndex==1 && prepared==null)
        {
            if(fromWindow!=null)
            {
                if(recent==null || recent.Recall(device,volume,out var path,out var index)!=fromWindow ||
                    path!=LogFile.Text || index!=IndexFile.Text || DeviceCode.Text!=fromWindow.Encode())
                    throw new IOException(SetupText.ReselectDeviceReceipt);
                return Attachment(volume);
            }
            if(loadedName!=null)return Attachment(volume);
        }
        if(GuideMode.SelectedIndex!=0 || prepared is not {} p || p.Revision!=editVersion ||
            p.Volume!=volume || p.Log!=LogFile.Text || p.Index!=IndexFile.Text)
            throw new IOException(SetupText.RecheckDevice);
        return volume.Attach(device,drive,p.Index,p.Digest,p.Log,true);
    }

    async Task ApplyGuide(DeviceVolume volume)
    {
        if(!guided || letter==null || GuideMode.SelectedIndex is not (0 or 1) ||
            !Acknowledge.IsEnabled || Acknowledge.IsChecked!=true)return;
        if(prepared!=null || GuideMode.SelectedIndex==1)
        {
            try{Request=GuideRequest(volume);}
            catch when(fromWindow!=null)
            {
                Change(()=>{});
                throw;
            }
            DialogResult=true;
            return;
        }
        string log=LogFile.Text,index=DeviceWorkspaces.CompanionIndex(volume.VolumeId,log);
        long revision=editVersion;
        if(index!=IndexFile.Text || ops.PreviewNew is not {} previewNew)
            throw new IOException(SetupText.UnknownLocation);
        bool SameSelection()=>!closed && revision==editVersion && Selected==volume && LogFile.Text==log &&
            IndexFile.Text==index && GuideMode.SelectedIndex==0;
        await Run(async (cancel,progress)=>
        {
            await Task.Run(()=>previewNew(volume,log),cancel);
            cancel.ThrowIfCancellationRequested();
            if(!SameSelection())throw new IOException(SetupText.LocationChanged);
            var r=await ops.Capture(volume,index,cancel,progress);
            if(!VerifiedIndex(r,volume))throw new IOException(SetupText.WrongDisk);
            string digest=r.IndexSha256;
            // A cancel after publication must not hide the saved index or
            // continue to a mount. Return to a separate confirmation instead.
            remember(new(SetupText.PartitionIndex,Path.GetFileName(index),volume.VolumeId,volume.Checkpoint,digest));
            if(cancel.IsCancellationRequested || !SameSelection())
                throw new IOException(SetupText.NotOpened);
            prepared=new(volume,index,log,digest,revision);
            Acknowledge.IsChecked=false;
        });
    }
}

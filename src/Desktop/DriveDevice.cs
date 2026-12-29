using System.IO;
using System.Windows;
using System.Windows.Controls;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    // These receipts stay in the initiating window. Never look up a workspace
    // by a display name or send its digest to the clipboard automatically.
    internal static bool CanUseDevice(DriveChoice choice)=>choice is
        {Review:false,Request:{Device:{HasHardwareToken:true,Size:>0 and <=(16L<<40)},Snapshot:null,
            AllowPartial:false,Demo:false,Images.Length:0}} &&
        (choice.Request.Volume==null || choice.CurrentDeviceVolume!=null);

    internal RecentDeviceEdits RecentEdits {get;}=new();

    internal void RememberDevice(DeviceReceipt receipt)
    {
        if(receipt.Sha256.Length!=64 || !receipt.Sha256.All(char.IsAsciiHexDigit) ||
            receipt.Sha256.All(c=>c=='0') || receipt.Volume==Guid.Empty || receipt.Checkpoint==0 ||
            string.IsNullOrWhiteSpace(receipt.FileName) ||
            receipt.Pair is {} pair && (pair.VolumeId!=receipt.Volume || pair.Checkpoint!=receipt.Checkpoint ||
                pair.WorkspaceSha256!=receipt.Sha256))
            throw new IOException(DriveText.ReceiptIncomplete);
        DisplayReceipt(receipt);
    }

    internal string RecordDeviceEnd(DriveStatus ended)
    {
        if(ended is not {ReadOnly:false,SourceKind:"device",DeviceWorkspace:not null,WorkspaceName:{} file,
            WorkspaceSha256:{} digest,ActiveReads:0,OpenReadHandles:0,Errors:0})
            throw new IOException(DriveText.WorkspaceDigestMissing);
        RememberDevice(new(ended.WorkspaceGeneration==0?DriveText.EmptyWorkspace:DriveText.ClosedCommits(ended.WorkspaceGeneration),file,
            ended.VolumeId,ended.Checkpoint,digest,DeviceWorkspaceReceipt.Capture(ended)));
        RecentEdits.Closed(ended);
        closing=false; // Do not dismiss a just-issued final receipt on window close.
        return digest;
    }

    void ReceiptSelected(object sender,SelectionChangedEventArgs e)
    {
        SavedDigest.Clear();
        SavedKey.Clear();
        SavedHistory.Visibility=Visibility.Collapsed;
        ReceiptOwner.Text="";
        CopySaved.Content=DriveText.CopyDigest;
        CopyKey.Content=DriveText.CopyKey;
        KeyPurpose.Text=DriveText.ContinuationHint;
        System.Windows.Automation.AutomationProperties.SetName(SavedKey,DriveText.ContinuationKey);
        ExportDevice.Visibility=ExportReceipt.Visibility=Visibility.Collapsed;
        switch(HistoryRows.SelectedItem)
        {
            case DeviceReceipt device:
                SavedDigest.Text=device.Sha256;
                ReceiptOwner.Text=DriveText.DeviceHash(device.Volume);
                if(device.Pair is {} pair)
                {
                    ExportDevice.Visibility=Visibility.Visible;
                    SavedKey.Text=pair.Encode();
                    KeyPurpose.Text=DriveText.ReceiptNote;
                    CopyKey.Content=DriveText.CopyDeviceReceipt;
                    System.Windows.Automation.AutomationProperties.SetName(SavedKey,DriveText.SessionReceipt);
                    SavedHistory.Visibility=Visibility.Visible;
                }
                break;
            case ImageLog journal:
                SavedDigest.Text=journal.Digest;
                ReceiptOwner.Text=DriveText.JournalHash(Label(journal.Image),journal.Volume);
                break;
            case Publication image:
                SavedDigest.Text=image.Digest;
                if(image.Receipt!=null)ExportReceipt.Visibility=Visibility.Visible;
                ReceiptOwner.Text=image.WholeDisk?DriveText.DiskHash:DriveText.VolumeHash(image.Volume);
                if(image.Key!=null)
                {
                    SavedKey.Text=image.Key;
                    SavedHistory.Visibility=Visibility.Visible;
                }
                break;
        }
        RefreshSaved();
    }

    void CopySavedClick(object sender,RoutedEventArgs e)
    {
        var digest=HistoryRows.SelectedItem switch
        {
            DeviceReceipt device=>device.Sha256,
            Publication image=>image.Digest,
            ImageLog journal=>journal.Digest,
            _=>null
        };
        if(digest==null || digest!=SavedDigest.Text)return;
        try{Clipboard.SetText(digest);CopySaved.Content=DriveText.Copied;}
        catch(System.Runtime.InteropServices.ExternalException){CopySaved.Content=DriveText.CopyAgain;}
    }

    async void DeviceClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || pendingRecovery!=null ||
            Sources.SelectedItem is not DriveChoice choice || !CanUseDevice(choice))return;
        try
        {
            var dialog=new DeviceWorkspaceDialog(choice.Request.Device!,MountRuntime.Version==null?null:SelectedLetter(),
                choice.CurrentDeviceVolume,RememberDevice){Owner=this};
            if(dialog.ShowDialog()!=true || dialog.Request is not {} request)return;
            if(!ReferenceEquals(choice,Sources.SelectedItem) || request.Letter!=SelectedLetter() ||
                !ReferenceEquals(request.Device,choice.Request.Device))
                throw new IOException(DriveText.DeviceChanged);
            await ConnectDeviceEdits(request,null,DriveController.StartAsync);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    internal Task ConnectDeviceEdits(DriveRequest request,HomeDisk? disk,
        Func<DriveRequest,CancellationToken,IProgress<string>,Task<DriveStatus>> open)=>Run(async cancel=>
    {
        if(disk!=null)
        {
            await Populate(cancel);
            cancel.ThrowIfCancellationRequested();
            if(!ReferenceEquals(disk.Target,request.Device) || request.Letter is not char chosen ||
                CheckDeviceEdit(disk,chosen)!=chosen || request.Workspace==null || request.PartitionIndex==null)
                throw new IOException(DriveText.LocalSelectionChanged);
            EndHomeSelection();
        }
        if(request.Letter is not char letter || request.Device==null)
            throw new IOException(DriveText.LocalSelectionChanged);
        Say(disk==null?DriveText.PrepareDevice:DriveText.CheckDevice);
        var owner=running;
        bool complete=false;
        var progress=new Progress<string>(message=>
        {
            if(complete || owner!=running || cancel.IsCancellationRequested)return;
            if(NativeVolumes.TryReadPreparation(message,out var step,out int percent) &&
                (step==NativePreparationStep.CheckingPartitionIndex ||
                step==NativePreparationStep.CheckingEdits && !request.CreateWorkspace))
                Say(DriveText.OpeningPass(letter,step,percent),passPercent:percent);
            else Say(DriveText.DeviceStep(message,letter));
        });
        DriveStatus status;
        RecentEdits.Forget(request.Device.PartitionId);
        try{status=await open(request,cancel,progress);}
        catch
        {
            closing=false; // Leave an uncertain helper exit visible.
            throw;
        }
        finally{complete=true;}
        try
        {
            Say(DriveText.ConfirmingDrive(letter));
            if(disk!=null)RecentEdits.Started(request,status);
            await Populate(CancellationToken.None);
            var row=Cards.Items.OfType<DriveCard>().SingleOrDefault(x=>x.Status.SessionId==status.SessionId);
            if(row==null || !DriveController.SameConnection(status,row.Status) || row.Status.DeviceWorkspace==null || row.Status.DeviceWorkspace!=status.DeviceWorkspace ||
                row.Status.HostPid!=status.HostPid || row.Status.Letter!=status.Letter ||
                row.Status.VolumeSerialNumber!=status.VolumeSerialNumber)
                throw new IOException(DriveText.DeviceMismatch);
            Cards.UpdateLayout();
            (Cards.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement)?.BringIntoView();
            if(disk!=null)
            {
                if(closing || cancel.IsCancellationRequested)
                {
                    closing=false;
                    Say(DriveText.DeviceConnected(status.Letter));
                    return;
                }
                await RevealChecked(row.Status,cancel);
                Say(DriveText.DeviceExplorer(status.Letter));
                return;
            }
            Say(DriveText.DeviceWorkspaceOpen(status.Letter,Label(status.WorkspaceName!))+
                DriveText.KeepDeviceReceipt);
        }
        catch(Exception error)
        {
            closing=false;
            Say(DriveText.DeviceRefresh(status.Letter)+Display.Error(error),true);
        }
    });
}

using System.IO;
using System.Windows;
using Apfs.Reader;
using Apfs.Mount;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    // Full paths stay in the initiating window. Another window can detach a
    // verified session but does not infer the directory from a display name.
    readonly Dictionary<Guid,(DriveStatus Start,string Path,string Backing)> nativeTargets=[];
    readonly Dictionary<string,string> editedCopies=new(StringComparer.OrdinalIgnoreCase);

    readonly Dictionary<string,(string Digest,string? HistoryKey)> previousImages=new(StringComparer.OrdinalIgnoreCase);
    string? displayedDigest;

    sealed record Publication(string Name,Guid Volume,int Xid,string Digest,string? Key,NativeVolumeReceipt? Receipt,bool WholeDisk=false)
    {
        public string Label {get;}=DriveText.ImageReceipt(DateTimeOffset.Now,DriveCenter.Label(Name),Xid);
        public override string ToString()=>Label;
    }

    void DisplayReceipt(object item)
    {
        HistoryRows.Items.Insert(0,item);
        HistoryRows.SelectedIndex=0;
        RefreshSaved();
        DeviceHistory.Visibility=Visibility.Visible;
    }

    readonly HashSet<NativeVolumeReceipt> exported=[];
    void RefreshSaved()
    {
        if(HistoryRows.Items.Count==0)return;
        HomeSaved.Visibility=Visibility.Collapsed;
        HomeSavedTitle.Text=HomeSavedHint.Text="";
        HistoryPanel.Header=DriveText.ReceiptCount(HistoryRows.Items.Count);
        if(SelectedImageCheck is {} check){ShowImageCheck(check);return;}
        if(!Everyday)return;
        if(SelectedDeviceReceipt is {} pair){ShowSavedDevice(pair);return;}
        if(SelectedReceipt is not {} receipt || HistoryRows.SelectedItem is not Publication item)return;
        bool done=exported.Contains(receipt);
        HomeSaved.Visibility=Visibility.Visible;
        HomeSavedTitle.Text=DriveText.SavedPrefix+Label(item.Name);
        HomeSavedHint.Text=done?DriveText.ReceiptInstructions:
            DriveText.ReceiptNeeded;
        HomeExport.Content=done?DriveText.SaveCopy:DriveText.SaveEditReceipt;
        HistoryPanel.Header=DriveText.ReceiptDetails(HistoryRows.Items.Count);
    }

    internal void RememberPublication(DriveStatus ended)
    {
        if(!NativeVolumes.HasPublicationReceipt(ended))
            throw new IOException(DriveText.ImageReceiptMissing);
        DisplayReceipt(new Publication(ended.NativeTargetName!,ended.NativeVolumeId!.Value,ended.NativeXid!.Value,
            ended.NativeDiskSha256??ended.NativeSha256!,ended.NativeHistoryKey,
            ended.NativeXid is not >=2 || ended.NativeExistingSha256!=null?null:ended.NativeDisk!=null?
                NativeVolumeReceipt.CaptureDisk(ended):NativeVolumeReceipt.Capture(ended),
            WholeDisk:ended.NativeDisk!=null));
        closing=false;
    }

    internal NativeVolumeReceipt? SelectedReceipt=>HistoryRows.SelectedItem is Publication {Receipt:{} receipt} image &&
        image.Digest==SavedDigest.Text && (image.Key??"")==SavedKey.Text?receipt:null;

    async void ExportReceiptClick(object sender,RoutedEventArgs e)
    {
        if(sender==HomeExport && SelectedImageCheck is {} check){await ChooseCheckDestination(check);return;}
        if(sender==HomeExport && Everyday && SelectedDeviceReceipt!=null){ExportDeviceClick(sender,e);return;}
        if(running!=null || closing || SelectedReceipt is not {} receipt)return;
        try
        {
            var picker=new SaveFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CreateTestFile=false,CreatePrompt=false,OverwritePrompt=false,
                AddExtension=true,DefaultExt=".apfsreceipt",Filter=DriveText.ReceiptFilter,
                FileName=$"APFS-{receipt.Xid}-{receipt.Sha256[..12]}.apfsreceipt",
                Title=Everyday?DriveText.ChooseReceiptPath:DriveText.TrustedReceiptPath
            };
            if(picker.ShowDialog(this)!=true || running!=null || closing)return;
            if(!ReferenceEquals(SelectedReceipt,receipt))throw new IOException(DriveText.ReceiptChanged);
            await ExportVolumeReceipt(receipt,picker.FileName);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }

    internal Task ExportVolumeReceipt(NativeVolumeReceipt receipt,string path)=>Run(async cancel=>
    {
        if(!ReferenceEquals(SelectedReceipt,receipt))throw new IOException(DriveText.ReceiptChanged);
        Say(Everyday?DriveText.SavingEditReceipt:DriveText.SavingImageReceipt);
        await Task.Run(()=>receipt.SaveNew(path,cancel),cancel);
        exported.Add(receipt);
        RefreshSaved();
        Say(Everyday?DriveText.EditReceiptSaved:DriveText.ImageReceiptSaved(receipt.Xid));
    });

    internal string? SelectedCode=>HistoryRows.SelectedItem switch
    {
        Publication {Key:{} key} image when image.Digest==SavedDigest.Text && key==SavedKey.Text=>key,
        DeviceReceipt {Pair:{} pair} when pair.WorkspaceSha256==SavedDigest.Text && pair.Encode()==SavedKey.Text=>SavedKey.Text,
        _=>null
    };

    void CopyKeyClick(object sender,RoutedEventArgs e)
    {
        if(SelectedCode is not {} key)return;
        try{Clipboard.SetText(key);CopyKey.Content=DriveText.Copied;}
        catch(System.Runtime.InteropServices.ExternalException){CopyKey.Content=DriveText.CopyAgain;}
    }

    void CopyDigestClick(object sender,RoutedEventArgs e)
    {
        if(displayedDigest is not {Length:64} digest || !Notice.Text.Contains(digest,StringComparison.Ordinal))return;
        try{Clipboard.SetText(digest);CopyDigest.Content=DriveText.Copied;}
        catch(System.Runtime.InteropServices.ExternalException){CopyDigest.Content=DriveText.CopyAgain;}
    }

    internal NewVolumeDialog ResumeDialog()
    {
        var request=(Sources.SelectedItem as DriveChoice)?.Request;
        string image=request is {Device:null,Demo:false,Images:[var path],Checkpoint:null,Snapshot:null} &&
            (path.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase) ||
             path.EndsWith(".img",StringComparison.OrdinalIgnoreCase))?path:"";
        if(Everyday)
        {
            // A saved name never establishes a directory. Preselect only
            // a unique full path already bound in this window to this output.
            image="";
            if(HistoryRows.SelectedItem is Publication saved && SelectedReceipt is {} trusted)
            {
                var paths=previousImages.Where(p=>p.Value.Digest==trusted.Sha256 &&
                    Path.GetFileName(p.Key)==saved.Name && p.Value.HistoryKey==trusted.HistoryKey).Take(2).ToArray();
                if(paths.Length==1)image=paths[0].Key;
            }
        }
        var dialog=new NewVolumeDialog(Everyday?null:SelectedLetter(),NativeVolumes.CapacityBytes,
            NativeVolumes.Preview,unverified,simple:Everyday){Owner=this};
        dialog.ContinueFrom(image,p=>previousImages.TryGetValue(p,out var saved)?saved.Digest:null,
            (p,digest)=>previousImages.TryGetValue(p,out var saved) && saved.Digest==digest?saved.HistoryKey:null);
        return dialog;
    }

    async void ContinueNativeClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || pendingRecovery!=null)return;
        try
        {
            if(MountRuntime.Version==null)throw new IOException(DriveText.EditRequiresRuntime);
            if(Everyday && await ResumeLocalEntry())return;
            var dialog=ResumeDialog();
            if(dialog.ShowDialog()!=true || dialog.ResumePlan is not {} plan)return;
            await StartVolume(dialog.Destination,dialog.SizeMiB,dialog.VolumeLabel,dialog.Letter,plan,
                dialog.PreservingHistory,dialog.SelectedHistoryKey);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }

    async void NativeClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || pendingRecovery!=null)return;
        try
        {
            if(MountRuntime.Version==null)throw new IOException(DriveText.CreateRequiresRuntime);
            var choice=ChooseNewDrive(d=>d.ShowDialog());
            if(choice.Local is {} local)await StartLocal(local);
            else if(choice.Image is {} dialog)
                await StartVolume(dialog.Destination,dialog.SizeMiB,dialog.VolumeLabel,dialog.Letter,
                    createDisk:dialog.CreateDisk);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }

    internal Task WatchNativeOpening(char letter,bool version,bool history,
        Func<CancellationToken,IProgress<string>,Task<DriveStatus>> open,
        Func<DriveStatus,CancellationToken,Task> confirm)=>Run(async cancel=>
    {
        if(Everyday)EndHomeSelection();
        string pending=Everyday?(version?DriveText.CreatingVersion(letter):DriveText.CreatingDrive(letter)):
            history?DriveText.CheckingHistory(letter):DriveText.PrepareNative(letter);
        Say(pending);
        var owner=running;
        bool complete=false;
        var progress=new Progress<string>(message=>
        {
            if(complete || owner!=running || cancel.IsCancellationRequested)return;
            if(NativeVolumes.TryReadPreparation(message,out var step,out int percent) &&
                step!=NativePreparationStep.CheckingPartitionIndex)
                Say(DriveText.OpeningPass(letter,step,percent),passPercent:percent);
            else Say(Everyday || UiLanguage.English?pending:message);
        });
        DriveStatus drive;
        try{drive=await open(cancel,progress);}
        catch(OperationCanceledException)
        {
            Say(DriveText.NativeCanceled,true);
            return;
        }
        finally{complete=true;}
        Say(DriveText.ConfirmingDrive(letter));
        await confirm(drive,cancel);
    });

    internal Task StartVolume(string path,int size,string label,char letter,NativeResumePlan? prior=null,
        bool continueHistory=false,string? historyKey=null,bool createDisk=false)=>WatchNativeOpening(letter,
        prior!=null,continueHistory,async (cancel,progress)=>
        {
            if(createDisk && (prior!=null || Everyday) || continueHistory && prior==null || !continueHistory && historyKey!=null ||
                prior!=null && (prior.MiB!=size || prior.Label!=label))
                throw new InvalidOperationException(DriveText.SourceChanged);
            return createDisk?await NativeVolumes.StartDiskAsync(path,size,label,letter,cancel:cancel,progress:progress):
                prior==null?await NativeVolumes.StartAsync(path,size,label,letter,cancel,progress):
                continueHistory?await NativeVolumes.ContinueAsync(prior,path,letter,cancel,progress,historyKey):
                await NativeVolumes.ResumeAsync(prior,path,letter,cancel,progress);
        },(drive,cancel)=>ConfirmNative(drive,letter,path,continueHistory?prior!.Image:NativeVolumes.BasePath(path),
            prior?.Sha256,continueHistory?prior!.Xid:null,null,cancel));

    async Task ConfirmNative(DriveStatus drive,char letter,string path,string backing,string? prior,
        int? historyStart,string? existing,CancellationToken cancel)
    {
        nativeTargets.Add(drive.SessionId,(drive,path,backing));
        try
        {
            await Populate(CancellationToken.None);
            var card=Cards.Items.OfType<DriveCard>().SingleOrDefault(x=>x.Status.SessionId==drive.SessionId);
            if(card==null || !DriveController.SameConnection(drive,card.Status) || card.Status.NativeVolumeId!=drive.NativeVolumeId ||
                card.Status.VolumeSerialNumber!=drive.VolumeSerialNumber || card.Status.Letter!=letter ||
                card.Status.NativePreviousSha256!=prior || card.Status.NativeDisk!=drive.NativeDisk ||
                card.Status.NativeHistoryStartXid!=historyStart || card.Status.NativeExistingSha256!=existing)
                throw new IOException(DriveText.WritableChanged);
            Cards.UpdateLayout();
            (Cards.ItemContainerGenerator.ContainerFromItem(card) as FrameworkElement)?.BringIntoView();
            if(Everyday)
            {
                if(closing || cancel.IsCancellationRequested)
                {
                    closing=false;
                    Say(DriveText.Created(letter));
                    return;
                }
                await RevealChecked(card.Status,cancel);
                Say(DriveText.CreatedExplorer(letter));
                return;
            }
            Say(DriveText.ReadyForEdit(letter,Label(Path.GetFileName(path))));
        }
        catch(Exception e)
        {
            closing=false;
            Say(DriveText.RefreshCreated(letter)+
                (e is OperationCanceledException?"":Display.Error(e)),true);
        }
    }

    void RememberNative(DriveStatus ended)
    {
        if(ended.NativeSha256 is not {Length:64} || !nativeTargets.Remove(ended.SessionId,out var known) ||
            !DriveController.SameConnection(known.Start,ended) || Path.GetFileName(known.Path)!=ended.NativeTargetName)return;
        if(ended.NativeExistingSha256!=null)editedCopies[known.Path]=ended.NativeDiskSha256??ended.NativeSha256;
        else if(ended.NativeXid>=2)previousImages[known.Path]=(ended.NativeDiskSha256??ended.NativeSha256,ended.NativeHistoryKey);
        // A generated GPT disk has a separate flat base. An edited disk
        // binds the journal to the complete original disk image.
        if(ended.NativeDisk!=null && ended.NativeExistingSha256==null)return;
        string log=NativeVolumes.WorkspacePath(known.Path);
        if(NativeImages.HasImageWorkspaceReceipt(ended) && Path.GetFileName(log)==ended.WorkspaceName &&
            Path.GetFileName(known.Backing)==ended.SourceName)
            closedLogs[log]=new(known.Backing,log,ended.WorkspaceSha256);
        // A drive can also be released from Home. Do not replace an advanced
        // draft or switch views merely because its publication was verified.
        if(Everyday)return;
        AddImage(known.Path);
        LocalChanges.IsChecked=false;
        ReviewSpace.IsChecked=true;
    }
}

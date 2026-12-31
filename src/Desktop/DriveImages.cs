using System.IO;
using System.Windows;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    readonly Dictionary<Guid,(DriveStatus Start,ImageInputs Inputs,bool Remember)> localSessions=[];
    readonly Dictionary<string,ImageInputs> closedLogs=new(StringComparer.OrdinalIgnoreCase);

    sealed record ImageLog(string Image,string File,Guid Volume,long Generation,string Digest,ImageWorkspaceReceipt? Check)
    {
        public string Label {get;}=DriveText.JournalReceipt(DateTimeOffset.Now,DriveCenter.Label(File),Generation);
        public override string ToString()=>Label;
    }

    internal void RememberImageLog(DriveStatus status)
    {
        if(!NativeImages.HasImageWorkspaceReceipt(status))
            throw new IOException(DriveText.JournalHashMissing);
        ImageWorkspaceReceipt? check=status is {Errors:0,NeedsAttention:false} &&
            (status.NativeTargetName==null || status.NativeExistingSha256!=null)?
            ImageWorkspaceReceipt.Capture(status):null;
        DisplayReceipt(new ImageLog(status.SourceName,status.WorkspaceName!,status.VolumeId,
            status.WorkspaceGeneration,status.WorkspaceSha256!,check));
        closing=false;
    }

    internal ImageInputs? CurrentImage()
    {
        if(Sources.SelectedItem is not DriveChoice {Review:false,Request:var request} ||
            request.Demo || request.Device!=null || request.Images.Length!=1 || request.Snapshot!=null ||
            request.Checkpoint is 0 or >int.MaxValue ||
            request.ExpectedVolumeXid!=null && request.ExpectedVolumeXid!=request.Checkpoint ||
            createLog || logPath==null || LocalChanges.IsChecked!=true)
            return null;
        string image=request.Images[0];
        if(!Path.IsPathFullyQualified(image) || !image.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase))
            return null;
        return new(image,logPath,ExpectedEdits);
    }

    // A verified journal includes the source identity. A rename of the
    // selected image must not disable checking the same workspace file.
    string? ExpectedEdits=>LocalChanges.IsChecked==true && !createLog && logPath!=null &&
        Sources.SelectedItem is DriveChoice{Request.Images.Length:1}?
            closedLogs.TryGetValue(logPath,out var saved)?saved.Expected:importedCheck?.WorkspaceSha256:null;

    internal sealed record ConnectionPlan(DriveRequest Request,string? Expected)
    {
        internal Task<DriveStatus> Start(CancellationToken cancel,IProgress<string> progress)=>
            Expected==null?DriveController.StartAsync(Request,cancel,progress):
                DriveController.ReopenImageWorkspaceAsync(Request,Expected,cancel,progress);
    }

    internal ConnectionPlan PlanConnection(char letter)
    {
        if(Sources.SelectedItem is not DriveChoice selected)throw new IOException(DriveText.SelectLocal);
        bool edit=LocalChanges.IsChecked==true;
        if(edit && (logPath==null || selected.Review))throw new IOException(DriveText.SelectLocal);
        var request=selected.Request with {ResourceStreams=Streams.IsChecked==true,CheckSpace=ReviewSpace.IsChecked==true,
            Workspace=edit?logPath:null,CreateWorkspace=edit && createLog,
            Letter=letter,AllowPartial=selected.Review && AllowRisk.IsChecked==true};
        return new(request,ExpectedEdits);
    }

    void RefreshImageAction()
    {
        var pair=CurrentImage();
        RefreshCheckSelection();
        EarlierLog.Visibility=SaveImage.Visibility=pair==null?Visibility.Collapsed:Visibility.Visible;
        SaveImage.ToolTip=pair?.Expected==null?
            DriveText.ExportHintDisconnected:
            DriveText.ExportDigest;
    }

    internal void StartedImage(DriveStatus status,ConnectionPlan plan,bool remember=false)
    {
        // Keep the previously trusted value until we receive a clean
        // disconnect for this exact session, including its volume identity.
        if(status is not {SourceKind:"image",ReadOnly:false} ||
            plan.Request is not {Images:[string image],Workspace:string file} ||
            Path.GetFileName(file)!=status.WorkspaceName || Path.GetFileName(image)!=status.SourceName)return;
        if(plan.Request.CreateWorkspace)closedLogs.Remove(file);
        localSessions[status.SessionId]=(status,new(image,file,plan.Expected),remember && status.LocalDrive);
        RefreshImageAction();
    }

    internal bool RememberFinal(DriveStatus status)
    {
        if(!localSessions.TryGetValue(status.SessionId,out var owned) ||
            !DriveController.SameConnection(owned.Start,status) || !NativeImages.HasImageWorkspaceReceipt(status) ||
            status.Errors!=0 || status.WorkspaceSha256 is not {} digest ||
            status.WorkspaceGeneration<owned.Start.WorkspaceGeneration ||
            status.WorkspaceBytes<owned.Start.WorkspaceBytes)return false;
        localSessions.Remove(status.SessionId);
        if(string.Equals(logPath,owned.Inputs.Workspace,StringComparison.OrdinalIgnoreCase))ResetImageCheck();
        closedLogs[owned.Inputs.Workspace]=owned.Inputs with{Expected=digest};
        RefreshImageAction();
        return true;
    }

    internal HistoryDialog? EarlierDialog()
    {
        if(closing || running!=null || pendingRecovery!=null || CurrentImage() is not {} inputs ||
            Sources.SelectedItem is not DriveChoice selected || !RecoverySource(selected,inputs.Workspace))return null;
        return new(selected.Request,inputs,()=>!closing && running==null && pendingRecovery==null &&
            RecoverySource(selected,inputs.Workspace) && CurrentImage()==inputs);
    }

    void EarlierClick(object sender,RoutedEventArgs e)
    {
        try
        {
            var dialog=EarlierDialog();
            if(dialog==null)return;
            dialog.Owner=this;
            dialog.ShowDialog();
            if(dialog.Result is {} copy)Say(HistoryText.Saved+"    "+Label(copy));
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    internal ImageDialog NewImageDialog(bool save)
    {
        var pair=save?CurrentImage()??throw new IOException(DriveText.ExportChoose):null;
        return new(pair){Owner=this};
    }

    internal ImageDialog NewSaveDialog(DriveStatus drive)
    {
        if(!NativeImages.CanDetachAndSave(drive))
            throw new IOException(DriveText.ExportBlocked);
        return new(new(drive.SourceName,drive.WorkspaceName!,Live:drive)){Owner=this};
    }

    async void DetachAndSaveClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || sender is not FrameworkElement{DataContext:DriveCard card})return;
        try
        {
            var dialog=NewSaveDialog(card.Status);
            bool choose=dialog.ShowDialog()==true;
            await AfterSave(dialog,choose);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }

    internal Task AfterSave(ImageDialog dialog,bool choose)=>Run(async _=>
    {
        string? outcome=null;
        bool reminder=false;
        if(dialog.Detached is {} pair)
        {
            var (_,saved)=await EndImageSession(pair.Status);
            RememberImageLog(pair.Status);
            localSessions.Remove(pair.Status.SessionId);
            if(string.Equals(logPath,pair.Workspace,StringComparison.OrdinalIgnoreCase))ResetImageCheck();
            closedLogs[pair.Workspace]=new(pair.Image,pair.Workspace,pair.Status.WorkspaceSha256);
            RefreshImageAction();
            if(choose && dialog.Result is {} result)ChooseResult(result);
            else if(dialog.Result==null)
            {
                // Recover the offline pair even if the window that originally
                // mounted this drive was closed. Never reconnect it automatically.
                AddImage(pair.Image);
                LocalChanges.IsChecked=true;
                SelectLog(pair.Workspace,false);
                outcome=DriveText.ExportIncomplete(pair.Status.Letter);
            }
            else outcome=DriveText.ExportComplete(pair.Status.Letter,Label(dialog.Result.Path));
            reminder=DriveCard.ReviewHint(pair.Status)!="";
            if(reminder)outcome=WithReadReminder(pair.Status,outcome??Notice.Text);
            if(saved!=null)outcome=CheckOutcome(outcome??Notice.Text,saved);
            reminder|=saved==false;
        }
        try
        {
            await Populate(CancellationToken.None);
            if(outcome!=null)Say(outcome,reminder || dialog.Result==null);
        }
        catch(Exception ex){Say((outcome??"")+DriveText.RefreshFailed+Display.Error(ex),true);}
    },false);

    internal void ChooseResult(ImageResult result)
    {
        AddImage(result.Path);
        bool blank=result.Generation==null;
        LocalChanges.IsChecked=blank;
        Say(blank?DriveText.ExportEdit:
            DriveText.ExportReadOnly);
        if(blank)NewLog.Focus();
        else Sources.Focus();
    }

    void ImageClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing)return;
        try
        {
            var dialog=NewImageDialog(sender==SaveImage);
            if(dialog.ShowDialog()==true && dialog.Result is {} result)
            {
                ChooseResult(result);
                if(dialog.RecoverySaved)Say(LocalDriveText.FreshnessUnknown,true);
            }
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }
}

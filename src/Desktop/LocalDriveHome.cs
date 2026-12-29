using Apfs.Reader;
using System.IO;
using System.Windows;

namespace Apfs.Desktop;

// Keep application launches and disk discovery out of window construction.
// Tests supply a journal creator and a connector with no Windows drive.
internal sealed record LocalDriveOperations(
    Func<string,string,CancellationToken,Task<CreatedLocalDrive>> Create,
    Func<DriveRequest,string,CancellationToken,IProgress<string>,Task<DriveStatus>> Connect,
    Func<string,string?,long?,char,CancellationToken,IProgress<string>,Task<DriveStatus>> View)
{
    internal static LocalDriveOperations Local {get;}=new(
        (workspace,label,cancel)=>Task.Run(()=>LocalDrives.Create(workspace,label,cancel),cancel),
        (request,digest,cancel,updates)=>Task.Run(()=>DriveController.ReopenImageWorkspaceAsync(request,digest,cancel,updates),cancel),
        (workspace,digest,step,letter,cancel,updates)=>Task.Run(()=>step is {} selected?
            DriveController.PreviewEarlierLocalAsync(workspace,digest!,selected,letter,cancel,updates):
            DriveController.PreviewLocalAsync(workspace,digest,letter,cancel,updates),cancel));
}

public partial class DriveCenter
{
    internal LocalDriveOperations LocalOps {get;init;}=LocalDriveOperations.Local;
    string? lastCreatedWorkspace;

    // Never infer that a sibling exists, or that a name grants permission
    // to edit. Reconstruct only names that round-trip through the same
    // validation as a new local drive. The host still validates both files.
    internal static string? MatchingWorkspace(string path)
    {
        const string suffix=".starter.apfs";
        if(!path.EndsWith(suffix,StringComparison.OrdinalIgnoreCase))return null;
        string file=path[..^suffix.Length]+".apfswork";
        try
        {
            return string.Equals(LocalDrives.StarterPath(file),path,StringComparison.OrdinalIgnoreCase)?file:null;
        }
        catch(Exception e) when(e is IOException or ArgumentException or InvalidDataException or NotSupportedException)
        {return null;}
    }

    internal Task OpenHomeImage(string path,Func<LocalDriveDialog,bool?>? choose=null)
    {
        if(!Everyday || running!=null || closing || pendingRecovery!=null)return Task.CompletedTask;
        string? pair=MatchingWorkspace(path);
        bool workspace=path.EndsWith(".apfswork",StringComparison.OrdinalIgnoreCase);
        if(pair!=null || workspace)
        {
            var dialog=new LocalDriveDialog(true,LocalCheck,pair??path,starter:pair!=null,selected:workspace){Owner=this,CheckOps=CheckOps};
            bool? accepted=choose==null?dialog.ShowDialog():choose(dialog);
            if(accepted!=true || !Everyday || running!=null || closing || pendingRecovery!=null)
                return Task.CompletedTask;
            if(dialog.HistorySource is {} prior && prior.Workspace==(pair??path) && !dialog.FixedImage &&
                dialog.Plan==null && dialog.ViewSource==null && dialog.CopySource==null)return EarlierLocal(prior);
            if(dialog.ViewSource is {} view && view.Workspace==(pair??path) && !dialog.FixedImage &&
                dialog.Plan==null && dialog.CopySource==null)return ViewLocal(view);
            if(dialog.CopySource is {} copy && copy.Workspace==(pair??path) && !dialog.FixedImage && dialog.Plan==null)
                return CopyFromLocal(copy);
            if(dialog.Plan is {} plan && !dialog.FixedImage && !plan.Create &&
                plan.Workspace==(pair??path))return StartLocal(plan);
            if(pair==null || !dialog.FixedImage || dialog.Plan!=null)return Task.CompletedTask;
        }
        return OpenFromHome(new(){Images=[path]});
    }

    internal string? LocalCheck(string workspace)
    {
        if(!closedLogs.TryGetValue(workspace,out var saved) || saved.Expected==null)return null;
        try
        {
            return string.Equals(saved.Image,LocalDrives.StarterPath(workspace),StringComparison.OrdinalIgnoreCase)?
                saved.Expected:null;
        }
        catch(Exception error) when(error is IOException or InvalidDataException or ArgumentException){return null;}
    }

    internal LocalDriveDialog LocalDialog(bool resume)
    {
        string workspace="";
        if(resume)
        {
            if(HistoryRows.SelectedItem is ImageLog row && SelectedImageCheck is {} check)
            {
                var matches=closedLogs.Values.Where(saved=>saved.Expected==check.WorkspaceSha256 &&
                    Path.GetFileName(saved.Workspace)==row.File && LocalCheck(saved.Workspace)==saved.Expected)
                    .Take(2).ToArray();
                if(matches.Length==1)workspace=matches[0].Workspace;
            }
            else if(lastCreatedWorkspace is {} last && LocalCheck(last)!=null)workspace=last;
        }
        return new(resume,LocalCheck,workspace){Owner=this,CheckOps=CheckOps};
    }

    // Only the explicit secondary action hands control to the existing
    // fixed-capacity creator. Cancel never opens another dialog.
    async Task<bool> ResumeLocalEntry()
    {
        var dialog=LocalDialog(true);
        if(dialog.ShowDialog()!=true)return true;
        if(dialog.FixedImage)return false;
        if(dialog.HistorySource is {} prior)await EarlierLocal(prior);
        else if(dialog.ViewSource is {} view)await ViewLocal(view);
        else if(dialog.CopySource is {} copy)await CopyFromLocal(copy);
        else if(dialog.Plan is {} plan)await StartLocal(plan);
        return true;
    }

    Task CopyFromLocal(ImageInputs input)
    {
        if(!Everyday || closing || running!=null || pendingRecovery!=null || !input.ClosedLocal ||
            LocalCheck(input.Workspace) is {} known && known!=input.Expected)
            throw new IOException(DriveText.ReceiptChanged);
        var save=new ImageDialog(input){Owner=this};
        bool open=save.ShowDialog()==true;
        if(save.Result is {} result)
        {
            if(open && !closing && Everyday && running==null && pendingRecovery==null)
                return OpenFromHome(new(){Images=[result.Path]});
            Say(LocalDriveText.SavedCopy(Label(result.Path)));
        }
        return Task.CompletedTask;
    }

    internal Task StartLocal(LocalDrivePlan plan)=>Run(async cancel=>
    {
        if(!Everyday || pendingRecovery!=null || plan.Create==(plan.Expected!=null))
            throw new IOException(DriveText.SourceChanged);
        string file=plan.Workspace;
        var request=LocalDrives.Connection(file);
        string image=request.Images[0];
        Say(DriveText.CheckingDrives);
        await Populate(cancel);
        cancel.ThrowIfCancellationRequested();
        var active=Cards.Items.Cast<DriveCard>().Select(c=>c.Status).ToArray();
        string? known=LocalCheck(file);
        if(!plan.Create && known!=null && known!=plan.Expected)throw new IOException(DriveText.ReceiptChanged);

        if(plan.Remember)
        {
            // Fail before creating or connecting if this check belongs to a
            // different revision. Save rechecks the same condition at exit.
            ImageWorkspaceReceipt? stored;
            try{stored=await Task.Run(()=>CheckOps.Read(file,cancel),cancel);}
            catch(OperationCanceledException){throw;}
            catch(Exception){throw new IOException(LocalDriveText.CannotKeep);}
            cancel.ThrowIfCancellationRequested();
            if(stored!=null && stored.WorkspaceSha256!=plan.Expected)throw new IOException(LocalDriveText.CannotKeep);
        }

        // A matching name on another drive is never enough. Only reveal a
        // live session for this exact pair, after two fresh identity checks.
        foreach(var item in localSessions.Values)
        {
            if(!string.Equals(file,item.Inputs.Workspace,StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(image,item.Inputs.Image,StringComparison.OrdinalIgnoreCase))continue;
            if(unverified.Contains(item.Start.Letter))throw new IOException(DriveText.RetryLetter(item.Start.Letter));
            var current=active.SingleOrDefault(a=>a.SessionId==item.Start.SessionId);
            if(current==null)continue;
            if(plan.Create || !current.LocalDrive || !DriveController.SameConnection(item.Start,current) ||
                known==null || known!=plan.Expected)
                throw new IOException(DriveText.RefreshDrive);
            EndHomeSelection();
            await RevealChecked(current,cancel,plan.Remember?plan.Expected:null);
            return;
        }
        char letter=FreeHomeLetter(active);
        if(letter==default)throw new IOException(DriveText.NoFreeLetters);
        request=request with{Letter=letter};
        EndHomeSelection();
        string digest;
        ImageResult? starter=null;
        if(plan.Label is {} label)
        {
            Say(LocalDriveText.Creating);
            var created=await LocalOps.Create(file,label,cancel);
            if(created.Workspace!=file || created.Starter.Path!=image || created.Starter.Label!=label)
                throw new IOException(DriveText.SourceChanged);
            starter=created.Starter;
            digest=created.InitialWorkspaceSha256;
            // Keep the verified header even if no drive letter can be
            // assigned, so retrying in this window needs no new files.
            closedLogs[file]=new(image,file,digest);
            lastCreatedWorkspace=file;
        }
        else digest=plan.Expected!;
        cancel.ThrowIfCancellationRequested();
        var drive=await WatchLocalOpening(letter,false,cancel,updates=>LocalOps.Connect(request,digest,cancel,updates));
        await ShowNewLocal(drive,letter,cancel,()=>
        {
            if(!drive.LocalDrive || !NativeImages.CanDetachAndSave(drive) ||
                drive.WorkspaceName!=Path.GetFileName(file) || drive.SourceName!=Path.GetFileName(image) ||
                starter!=null && (drive.ContainerId!=starter.ContainerId || drive.VolumeId!=starter.VolumeId ||
                    drive.VolumeName!=starter.Label || drive.Capacity!=starter.Bytes) || localSessions.ContainsKey(drive.SessionId))
                throw new IOException(DriveText.WritableChanged);
            closedLogs[file]=new(image,file,digest);
            StartedImage(drive,new(request,digest),plan.Remember);
        });
    });

    async Task<DriveStatus> WatchLocalOpening(char letter,bool preview,CancellationToken cancel,
        Func<IProgress<string>,Task<DriveStatus>> connect)
    {
        string pending=preview?LocalDriveText.CheckingPreview:LocalDriveText.Opening;
        Say(pending);
        var owner=running;
        bool complete=false;
        var progress=new Progress<string>(message=>
        {
            if(complete || owner!=running || cancel.IsCancellationRequested)return;
            if(NativeVolumes.TryReadPreparation(message,out var step,out int percent) &&
                (step==NativePreparationStep.CheckingEdits || preview && step==NativePreparationStep.RecheckingEdits))
                Say(DriveText.OpeningPass(letter,step,percent),passPercent:percent);
            else Say(pending);
        });
        try{return await connect(progress);}
        finally{complete=true;}
    }

    async Task ShowNewLocal(DriveStatus drive,char letter,CancellationToken cancel,Action remember)
    {
        try
        {
            if(drive.Letter!=letter || drive.Errors!=0 || !DriveController.SameConnection(drive,drive))
                throw new IOException(DriveText.SourceChanged);
            remember();
            if(!cancel.IsCancellationRequested)Say(DriveText.ConfirmingDrive(letter));
            await Populate(CancellationToken.None);
            var card=Cards.Items.OfType<DriveCard>().SingleOrDefault(c=>DriveController.SameConnection(drive,c.Status));
            if(card==null || unverified.Contains(letter))throw new IOException(DriveText.LetterUnconfirmed);
            Cards.UpdateLayout();
            (Cards.ItemContainerGenerator.ContainerFromItem(card) as FrameworkElement)?.BringIntoView();
            if(closing || cancel.IsCancellationRequested)
            {
                closing=false;
                Say(DriveText.ExplorerPending(letter));
                return;
            }
            await RevealChecked(card.Status,cancel);
        }
        catch(Exception error)
        {
            // The worker may already be independent. Do not detach on an
            // Explorer failure, and never open an unconfirmed letter.
            closing=false;
            Say(DriveText.RefreshConnected(letter)+
                (error is OperationCanceledException?"":Display.Error(error)),true);
        }
    }
}

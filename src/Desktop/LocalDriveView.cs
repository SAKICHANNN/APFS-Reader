using Apfs.Reader;
using System.IO;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    // A basename cannot identify two drives stored in different folders.
    // Reuse only a session this window opened with these exact inputs.
    readonly Dictionary<Guid,(DriveStatus Start,ImageInputs Inputs)> localViews=[];

    internal Task ViewLocal(ImageInputs input)=>Run(async cancel=>
    {
        if(!Everyday || pendingRecovery!=null || !input.ClosedLocal || input.Live!=null ||
            LocalDrives.StarterPath(input.Workspace)!=input.Image)
            throw new IOException(DriveText.SourceChanged);
        Say(DriveText.CheckingDrives);
        await Populate(cancel);
        cancel.ThrowIfCancellationRequested();
        var active=Cards.Items.Cast<DriveCard>().Select(c=>c.Status).ToArray();
        if(LocalCheck(input.Workspace) is {} known && known!=input.Expected)
            throw new IOException(DriveText.ReceiptChanged);
        foreach(var (key,item) in localViews.ToArray())
        {
            var same=string.Equals(input.Workspace,item.Inputs.Workspace,StringComparison.OrdinalIgnoreCase);
            if(unverified.Contains(item.Start.Letter))
            {
                if(same)throw new IOException(DriveText.RetryLetter(item.Start.Letter));
                continue;
            }
            var current=active.SingleOrDefault(a=>a.SessionId==key);
            if(current==null){localViews.Remove(key);continue;}
            if(!same)continue;
            if(item.Inputs.Expected!=input.Expected || !DriveController.SameConnection(item.Start,current))
                throw new IOException(LocalDriveText.PreviewBusy);
            EndHomeSelection();
            await RevealChecked(current,cancel);
            return;
        }
        if(localSessions.Values.Any(item=>string.Equals(input.Workspace,item.Inputs.Workspace,
            StringComparison.OrdinalIgnoreCase) && active.Any(a=>a.SessionId==item.Start.SessionId)))
            throw new IOException(LocalDriveText.PreviewBusy);
        char letter=FreeHomeLetter(active);
        if(letter==default)throw new IOException(DriveText.NoFreeLetters);
        EndHomeSelection();
        DriveStatus drive;
        try
        {
            drive=await WatchLocalOpening(letter,true,cancel,updates=>
                LocalOps.View(input.Workspace,input.Expected,letter,cancel,updates));
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            if(!UiLanguage.English)throw;
            throw new IOException(LocalDriveText.PreviewFailed,ex);
        }
        await ShowNewLocal(drive,letter,cancel,()=>
        {
            if(!drive.ReadOnly || drive.LocalPreviewChecked!=(input.Expected!=null) ||
                drive.SourceName!=Path.GetFileName(input.Workspace) || localViews.ContainsKey(drive.SessionId))
                throw new IOException(DriveText.SourceChanged);
            localViews.Add(drive.SessionId,(drive,input));
        });
    });
}

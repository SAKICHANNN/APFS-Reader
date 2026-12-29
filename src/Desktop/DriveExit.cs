using System.IO;
using System.Windows;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    // These are the verified objects captured at detach, not the editable text
    // or the current selection. Loose digests and live sessions are not keys.
    sealed record PendingReceipt(object Receipt,string Title,string Name)
    {
        internal void Save(ReceiptFolder folder,CancellationToken cancel)
        {
            if(Receipt is NativeVolumeReceipt volume)folder.SaveNew(Name,volume,cancel);
            else if(Receipt is ImageWorkspaceReceipt check)folder.SaveNew(Name,check,cancel);
            else folder.SaveNew(Name,(DeviceWorkspaceReceipt)Receipt,cancel);
        }
    }

    PendingReceipt[] pending=[];
    CancellationTokenSource? savingReceipts;
    bool dismissReceipts,pickingFolder;
    int saveAttempt;
    internal bool ReviewingReceipts=>ExitPane.Visibility==Visibility.Visible;
    internal string[] PendingNames=>pending.Select(row=>row.Name).ToArray();

    IEnumerable<(object Receipt,string Type,string File,long? Step)> Unsaved()
    {
        // The check file encodes only the full workspace digest. Reopening
        // without edits produces exactly the same file, so offer it once.
        var seen=new HashSet<string>(exportedChecks,StringComparer.Ordinal);
        foreach(object row in HistoryRows.Items)
        {
            if(row is Publication {Receipt:{} volume} image && !exported.Contains(volume))
                yield return (volume,DriveText.LocalDrive,image.Name,null);
            if(row is DeviceReceipt {Pair:{} pair} device && !deviceExports.Contains(pair))
                yield return (pair,DriveText.LocalDiskEdits,device.FileName,null);
            if(row is ImageLog {Check:{} check} log && seen.Add(check.WorkspaceSha256))
                yield return (check,DriveText.WorkspaceRecord(log.Generation),log.File,log.Generation);
        }
    }

    bool WaitingForChecks=>localSessions.Values.Any(item=>item.Remember);
    bool CurrentReceipts()=>Unsaved().Select(e=>e.Receipt).SequenceEqual(pending.Select(e=>e.Receipt),
        ReferenceEqualityComparer.Instance);

    void ReviewReceipts(string? warning=null)
    {
        closing=true;
        string stamp=DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss",System.Globalization.CultureInfo.InvariantCulture);
        string attempt=saveAttempt==0?"":$" ({saveAttempt+1})";
        pending=Unsaved().Select((item,index)=>
        {
            // Never use a disk label, workspace or image name as a path.
            // Include only a short, visible, alphanumeric hint after our prefix.
            bool image=item.Receipt is NativeVolumeReceipt;
            string hint=string.Concat(Path.GetFileNameWithoutExtension(item.File).Where(char.IsLetterOrDigit).Take(22));
            if(hint.Length==0)hint=image?DriveText.LocalDrive:DriveText.Disk;
            string suffix=image?"apfsreceipt":"apfsdevice";
            if(item.Receipt is ImageWorkspaceReceipt check)
            {
                hint+=$"-{item.Step:D4}-{check.WorkspaceSha256[..8]}";
                suffix="apfscheck";
            }
            return new PendingReceipt(item.Receipt,item.Type+"  ·  "+Label(item.File),
                $"APFS-{hint} {stamp}-{index+1:00}{attempt}.{suffix}");
        }).ToArray();
        ManagerSurface.IsEnabled=false;
        ManagerSurface.Visibility=Visibility.Collapsed;
        ExitPane.Visibility=Visibility.Visible;
        bool hasCheck=pending.Any(row=>row.Receipt is ImageWorkspaceReceipt);
        bool waiting=WaitingForChecks;
        bool empty=pending.Length==0;
        ExitTitle.Text=empty?LocalDriveText.ActiveTitle:
            hasCheck?DriveText.UnsavedRecords(pending.Length):DriveText.PendingCount(pending.Length);
        string hint=hasCheck?DriveText.KeepWorkspaceChecks:DriveText.SaveInstructions+DriveText.LostReceipts;
        ExitHint.Text=empty?LocalDriveText.ActiveHint:waiting?LocalDriveText.ActiveHint+"\n\n"+hint:hint;
        ExitWithout.Content=empty?LocalDriveText.CloseAnyway:hasCheck?DriveText.SkipRecords:DriveText.CloseWithoutSaving;
        ExitItems.ItemsSource=pending;
        ExitSave.Visibility=empty?Visibility.Collapsed:Visibility.Visible;
        ExitSave.Content=waiting?LocalDriveText.SaveCompleted:pending.Length==1?DriveText.SaveAndClose:DriveText.SaveClose;
        ExitMessage(warning);
        var target=waiting?ExitBack:ExitSave;
        if(!target.Focus() && IsVisible)
            _=Dispatcher.InvokeAsync(()=>
            {
                if(ReviewingReceipts && !ExitPane.IsKeyboardFocusWithin && target.IsVisible && target.IsEnabled)
                    target.Focus();
            },System.Windows.Threading.DispatcherPriority.Loaded);
    }

    void ExitMessage(string? text)
    {
        ExitNotice.Text=text??"";
        ExitNotice.Visibility=text==null?Visibility.Collapsed:Visibility.Visible;
    }

    bool ShouldReviewReceipts()
    {
        if(ReviewingReceipts)return !(dismissReceipts && savingReceipts==null && !pickingFolder && CurrentReceipts());
        if(!WaitingForChecks && !Unsaved().Any())return false;
        ReviewReceipts();
        return true;
    }

    void ExitBackClick(object sender,RoutedEventArgs e)
    {
        if(!ReviewingReceipts || pickingFolder)return;
        if(savingReceipts!=null)
        {
            ExitBack.IsEnabled=false;
            ExitMessage(DriveText.StoppingReceipts);
            savingReceipts.Cancel();
            return;
        }
        ExitItems.ItemsSource=null;
        pending=[];
        closing=false;
        ExitPane.Visibility=Visibility.Collapsed;
        ManagerSurface.Visibility=Visibility.Visible;
        ManagerSurface.IsEnabled=true;
        RefreshSaved();
        if(HomeExport.IsVisible)HomeExport.Focus();
        else if(DeviceHistory.IsVisible)HistoryPanel.Focus();
        else RefreshList.Focus();
    }

    void ExitWithoutClick(object sender,RoutedEventArgs e)
    {
        if(!ReviewingReceipts || pickingFolder || savingReceipts!=null)return;
        if(!CurrentReceipts()){ReviewReceipts(DriveText.PendingChanged);return;}
        dismissReceipts=true;
        try{Close();}
        finally{dismissReceipts=false;}
    }

    internal Func<string?>? SelectCheckFolder {get;init;}
    string? PickCheckFolder()
    {
        if(SelectCheckFolder!=null)return SelectCheckFolder();
        var picker=new OpenFolderDialog
        {
            Title=DriveText.SaveDirectory,
            Multiselect=false,DereferenceLinks=false,AddToRecent=false
        };
        return picker.ShowDialog(this)==true?picker.FolderName:null;
    }

    async void ExitSaveClick(object sender,RoutedEventArgs e)
    {
        if(!ReviewingReceipts || pending.Length==0 || pickingFolder || savingReceipts!=null)return;
        try
        {
            string? folder;
            pickingFolder=true;
            try{folder=PickCheckFolder();}
            finally{pickingFolder=false;}
            if(folder!=null)await SaveBeforeClose(folder);
        }
        catch(Exception ex){ExitMessage(Display.Error(ex));}
    }

    internal async Task SaveBeforeClose(string directory)
    {
        if(!ReviewingReceipts || pending.Length==0 || pickingFolder || savingReceipts!=null)return;
        if(!CurrentReceipts()){ReviewReceipts(DriveText.VerifyDestination);return;}
        var rows=pending;
        using var stop=new CancellationTokenSource();
        savingReceipts=stop;
        ExitSave.IsEnabled=ExitWithout.IsEnabled=false;
        ExitBack.Content=DriveText.StopSaving;
        ExitMessage(DriveText.SavingReceipts);
        string? warning=null;
        int done=0;
        try
        {
            await Task.Run(()=>
            {
                stop.Token.ThrowIfCancellationRequested();
                using var folder=new ReceiptFolder(directory);
                foreach(var row in rows)
                {
                    row.Save(folder,stop.Token);
                    done++;
                }
            });
        }
        catch(OperationCanceledException) when(stop.IsCancellationRequested){warning=DriveText.Stopped;}
        catch(Exception ex){warning=Display.Error(ex);}
        finally
        {
            // A cancellation or a collision cannot undo a completed publish.
            // Mark only the prefix that passed readback AND final rename.
            foreach(var row in rows.Take(done))
            {
                if(row.Receipt is NativeVolumeReceipt volume)exported.Add(volume);
                else if(row.Receipt is ImageWorkspaceReceipt check)exportedChecks.Add(check.WorkspaceSha256);
                else deviceExports.Add((DeviceWorkspaceReceipt)row.Receipt);
            }
            savingReceipts=null;
            ExitSave.IsEnabled=ExitBack.IsEnabled=ExitWithout.IsEnabled=true;
            ExitBack.Content=DriveText.Back;
        }
        if(Unsaved().Any())
        {
            saveAttempt++;
            ReviewReceipts((done==0?"":DriveText.SavedCount(done))+(warning??DriveText.ReceiptsChanged)+
                (stop.IsCancellationRequested?"":DriveText.UnsavedOnly));
            return;
        }
        ExitBackClick(this,new());
        if(warning!=null || stop.IsCancellationRequested || WaitingForChecks)
            Say(DriveText.AllSaved+warning+(WaitingForChecks?" "+LocalDriveText.AutoFinish:""),warning!=null);
        else Close();
    }
}

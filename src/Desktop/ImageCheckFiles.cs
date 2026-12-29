using Apfs.Reader;
using Microsoft.Win32;
using System.IO;
using System.Windows;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    readonly HashSet<string> exportedChecks=new(StringComparer.Ordinal);
    ImageWorkspaceReceipt? importedCheck;
    string? importedFile;
    long selectionVersion;

    internal ImageWorkspaceReceipt? SelectedImageCheck=>
        HistoryRows.SelectedItem is ImageLog{Check:{} check} row &&
        string.Equals(check.WorkspaceSha256,row.Digest,StringComparison.OrdinalIgnoreCase) &&
        SavedDigest.Text==row.Digest?check:null;

    void ShowImageCheck(ImageWorkspaceReceipt check)
    {
        if(HistoryRows.SelectedItem is not ImageLog row)return;
        bool done=exportedChecks.Contains(check.WorkspaceSha256);
        HomeSaved.Visibility=Visibility.Visible;
        HomeSavedTitle.Text=DriveText.SavedPrefix+Label(row.File);
        HomeSavedHint.Text=checksHere.Contains(check.WorkspaceSha256)?LocalDriveText.StoredHere:
            done?DriveText.CheckKept:DriveText.CheckOffer;
        HomeExport.Content=done?DriveText.SaveCopy:DriveText.SaveCheck;
        HistoryPanel.Header=DriveText.ReceiptDetails(HistoryRows.Items.Count);
    }

    async Task ChooseCheckDestination(ImageWorkspaceReceipt check)
    {
        if(running!=null || closing)return;
        try
        {
            var picker=new SaveFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CreateTestFile=false,CreatePrompt=false,OverwritePrompt=false,
                AddExtension=true,DefaultExt=".apfscheck",Filter=DriveText.CheckFilter,Title=DriveText.SaveCheckTitle,
                FileName=$"APFS-{DateTime.Now:yyyyMMdd-HHmmss}-{check.WorkspaceSha256[..8]}.apfscheck"
            };
            if(picker.ShowDialog(this)!=true || running!=null || closing)return;
            await SaveImageCheck(check,picker.FileName);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }

    internal Task SaveImageCheck(ImageWorkspaceReceipt check,string path)=>Run(async cancel=>
    {
        if(!ReferenceEquals(SelectedImageCheck,check))throw new IOException(DriveText.ReceiptChanged);
        Say(DriveText.SavingCheck);
        await Task.Run(()=>check.SaveNew(path,cancel),cancel);
        exportedChecks.Add(check.WorkspaceSha256);
        RefreshSaved();
        Say(DriveText.CheckKept);
    });

    void ResetImageCheck()
    {
        selectionVersion++;
        importedCheck=null;
        importedFile=null;
    }

    bool CanChooseCheck=>LocalChanges.IsChecked==true && !createLog && pendingRecovery==null &&
        logPath!=null && !closedLogs.ContainsKey(logPath) &&
        Sources.SelectedItem is DriveChoice{Review:false,Request.Images.Length:1};

    void RefreshCheckSelection()
    {
        PickImageCheck.Visibility=CanChooseCheck?Visibility.Visible:Visibility.Collapsed;
        PickImageCheck.Content=importedCheck==null?DriveText.UseCheck:DriveText.ChangeCheck;
        LocalHint.Text=ExpectedEdits==null?DriveText.FullRead:
            (importedFile==null?"":DriveText.CheckLabel(Label(importedFile)))+DriveText.CheckBeforeOpen;
    }

    async void PickImageCheckClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || !CanChooseCheck)return;
        try
        {
            long version=selectionVersion;
            var picker=new OpenFileDialog
            {
                AddToRecent=false,DereferenceLinks=false,CheckFileExists=true,Multiselect=false,
                DefaultExt=".apfscheck",Filter=DriveText.CheckFilter,Title=DriveText.OpenCheckTitle
            };
            if(picker.ShowDialog(this)!=true)return;
            if(version!=selectionVersion || !CanChooseCheck)throw new IOException(DriveText.ReceiptChanged);
            await LoadImageCheck(picker.FileName);
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }

    internal Task LoadImageCheck(string path)=>Run(async cancel=>
    {
        if(!CanChooseCheck)throw new IOException(DriveText.ReceiptChanged);
        long version=selectionVersion;
        Say(DriveText.ReadingCheck);
        try
        {
            var check=await Task.Run(()=>ImageWorkspaceReceipt.Load(path,cancel),cancel);
            cancel.ThrowIfCancellationRequested();
            if(version!=selectionVersion || !CanChooseCheck)throw new IOException(DriveText.ReceiptChanged);
            importedCheck=check;
            importedFile=Path.GetFileName(path);
            RefreshImageAction();
            Say(DriveText.CheckBeforeOpen);
        }
        catch
        {
            // A bad file must never leave an unchecked Connect action
            // enabled or an older choice silently selected.
            if(version==selectionVersion && CanChooseCheck){ResetLog();UpdateAction();}
            throw;
        }
    });
}

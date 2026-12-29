using System.IO;
using System.Windows;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    readonly HashSet<DeviceWorkspaceReceipt> deviceExports=[];
    internal DeviceWorkspaceReceipt? SelectedDeviceReceipt=>
        HistoryRows.SelectedItem is DeviceReceipt {Pair:{} pair} && SelectedCode==pair.Encode()?pair:null;

    void ShowSavedDevice(DeviceWorkspaceReceipt receipt)
    {
        if(HistoryRows.SelectedItem is not DeviceReceipt row)return;
        HomeSaved.Visibility=Visibility.Visible;
        bool done=deviceExports.Contains(receipt);
        HomeSavedTitle.Text=DriveText.EditsOnComputer(Label(row.FileName));
        HomeSavedHint.Text=done?DriveText.DeviceReceiptSaved:DriveText.DeviceReceiptNeeded;
        HomeExport.Content=done?DriveText.SaveCopy:DriveText.SaveDeviceReceipt;
        HistoryPanel.Header=DriveText.ReceiptDetails(HistoryRows.Items.Count);
    }

    async void ExportDeviceClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || SelectedDeviceReceipt is not {} receipt)return;
        try
        {
            var picker=new SaveFileDialog
            {
                CreateTestFile=false,AddToRecent=false,DereferenceLinks=false,CreatePrompt=false,
                OverwritePrompt=false,AddExtension=true,DefaultExt=".apfsdevice",
                Filter=DriveText.DeviceReceiptFilter,Title=DriveText.DeviceReceiptLocation,
                FileName=$"APFS-{DateTime.Now:yyyyMMdd-HHmmss}-{receipt.WorkspaceSha256[..8]}.apfsdevice"
            };
            if(picker.ShowDialog(this)!=true || running!=null || closing)return;
            if(!ReferenceEquals(SelectedDeviceReceipt,receipt))throw new IOException(DriveText.ReceiptChanged);
            await ExportDeviceReceipt(receipt,picker.FileName);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    internal Task ExportDeviceReceipt(DeviceWorkspaceReceipt receipt,string path)=>Run(async cancel=>
    {
        if(!ReferenceEquals(SelectedDeviceReceipt,receipt))throw new IOException(DriveText.ReceiptChanged);
        Say(DriveText.SavingDeviceReceipt);
        await Task.Run(()=>receipt.SaveNew(path,cancel),cancel);
        deviceExports.Add(receipt);
        RefreshSaved();
        Say(DriveText.DeviceReceiptSaved);
    });
}

public partial class DeviceWorkspaceDialog
{
    long editVersion;
    string? loadedName;
    bool CanSelectCode=>!Running && !closed && Paired && chosenCopy==null && Selected!=null &&
        IndexFile.Text.Length>0 && LogFile.Text.Length>0;

    async void PickCodeClick(object sender,RoutedEventArgs e)
    {
        if(!CanSelectCode)return;
        try
        {
            long version=editVersion;
            var picker=new OpenFileDialog{Title=SetupText.SelectDeviceReceipt,
                Filter=DriveText.DeviceReceiptFilter,AddToRecent=false,DereferenceLinks=false,
                CheckFileExists=true,Multiselect=false};
            if(picker.ShowDialog(this)!=true || closed)return;
            if(version!=editVersion || !CanSelectCode)throw new IOException(SetupText.ReselectDeviceReceipt);
            await LoadDeviceReceipt(picker.FileName);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    internal async Task LoadDeviceReceipt(string path)
    {
        if(!CanSelectCode || Selected is not {} volume)return;
        // Revoke the old selection even when the new file is missing,
        // canceled or belongs to a different disk. Never use its text as a path.
        Change(()=>{},keepIndex:true);
        long version=editVersion;
        string index=IndexFile.Text,log=LogFile.Text;
        await Run(async (cancel,_)=>
        {
            var receipt=await Task.Run(()=>DeviceWorkspaceReceipt.Load(path,cancel),cancel);
            cancel.ThrowIfCancellationRequested();
            if(closed || version!=editVersion || !Paired || Selected!=volume ||
                IndexFile.Text!=index || LogFile.Text!=log)
                throw new IOException(SetupText.ReselectDeviceReceipt);
            if(!receipt.Matches(device,volume))
                throw new IOException(SetupText.WrongReceipt);
            Change(()=>
            {
                DeviceCode.Text=receipt.Encode();
                loadedName=Path.GetFileName(path);
            },keepIndex:true);
        },receiptOnly:true);
    }

    void PasteCodeClick(object sender,RoutedEventArgs e)
    {
        if(!CanSelectCode || loadedName==null)return;
        Change(()=>{});
        DeviceCode.Focus();
    }
}

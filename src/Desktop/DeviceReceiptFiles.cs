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
        HomeSavedTitle.Text="改动已保存在电脑上  ·  "+Label(row.FileName);
        HomeSavedHint.Text=done?"设备凭证已另存。请同时保留原盘、索引和改动文件。":
            "关闭窗口前请另存设备凭证。下次编辑还需要原盘、索引和改动文件。";
        HomeExport.Content=done?"再存一份凭证":"保存设备凭证";
        HistoryPanel.Header=$"详细信息和其他保存记录  ·  {HistoryRows.Items.Count} 条";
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
                Filter="APFS 设备凭证|*.apfsdevice",Title="请将设备凭证另存到可信的本机位置",
                FileName=$"APFS-{DateTime.Now:yyyyMMdd-HHmmss}-{receipt.WorkspaceSha256[..8]}.apfsdevice"
            };
            if(picker.ShowDialog(this)!=true || running!=null || closing)return;
            if(!ReferenceEquals(SelectedDeviceReceipt,receipt))throw new IOException("保存记录已变化，请重新选择。");
            await ExportDeviceReceipt(receipt,picker.FileName);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    internal Task ExportDeviceReceipt(DeviceWorkspaceReceipt receipt,string path)=>Run(async cancel=>
    {
        if(!ReferenceEquals(SelectedDeviceReceipt,receipt))throw new IOException("保存记录已变化，请重新选择。");
        Say("正在保存并核对设备凭证…");
        await Task.Run(()=>receipt.SaveNew(path,cancel),cancel);
        deviceExports.Add(receipt);
        RefreshSaved();
        Say("设备凭证已另存并核对。请同时保留原盘、索引和改动文件。");
    });
}

public partial class DeviceWorkspaceDialog
{
    long editVersion;
    string? loadedName;
    bool CanSelectCode=>!Running && !closed && Paired && Selected!=null &&
        IndexFile.Text.Length>0 && LogFile.Text.Length>0;

    async void PickCodeClick(object sender,RoutedEventArgs e)
    {
        if(!CanSelectCode)return;
        try
        {
            long version=editVersion;
            var picker=new OpenFileDialog{Title="选择上次安全卸载后另存的设备凭证",
                Filter="APFS 设备凭证|*.apfsdevice",AddToRecent=false,DereferenceLinks=false,
                CheckFileExists=true,Multiselect=false};
            if(picker.ShowDialog(this)!=true || closed)return;
            if(version!=editVersion || !CanSelectCode)throw new IOException("选择已变化，请重新选择设备凭证。");
            await LoadDeviceReceipt(picker.FileName);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    internal async Task LoadDeviceReceipt(string path)
    {
        if(!CanSelectCode || Selected is not {} volume)return;
        // Revoke the old selection even when the new file is missing,
        // canceled or belongs to a different disk. Never use its text as a path.
        Change(()=>{});
        long version=editVersion;
        string index=IndexFile.Text,log=LogFile.Text;
        await Run(async (cancel,_)=>
        {
            var receipt=await Task.Run(()=>DeviceWorkspaceReceipt.Load(path,cancel),cancel);
            cancel.ThrowIfCancellationRequested();
            if(closed || version!=editVersion || !Paired || Selected!=volume ||
                IndexFile.Text!=index || LogFile.Text!=log)
                throw new IOException("选择已变化，请重新选择设备凭证。");
            if(!receipt.Matches(device,volume))
                throw new IOException("设备凭证与所选硬盘或卷版本不符。请检查硬盘和凭证。");
            Change(()=>
            {
                DeviceCode.Text=receipt.Encode();
                loadedName=Path.GetFileName(path);
            });
        },receiptOnly:true);
    }

    void PasteCodeClick(object sender,RoutedEventArgs e)
    {
        if(!CanSelectCode || loadedName==null)return;
        Change(()=>{});
        DeviceCode.Focus();
    }
}

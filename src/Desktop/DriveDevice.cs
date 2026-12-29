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

    internal void RememberDevice(DeviceReceipt receipt)
    {
        if(receipt.Sha256.Length!=64 || !receipt.Sha256.All(char.IsAsciiHexDigit) ||
            receipt.Sha256.All(c=>c=='0') || receipt.Volume==Guid.Empty || receipt.Checkpoint==0 ||
            string.IsNullOrWhiteSpace(receipt.FileName) ||
            receipt.Pair is {} pair && (pair.VolumeId!=receipt.Volume || pair.Checkpoint!=receipt.Checkpoint ||
                pair.WorkspaceSha256!=receipt.Sha256))
            throw new IOException("收到的设备回执不完整，请核对来源。");
        DisplayReceipt(receipt);
    }

    internal string RecordDeviceEnd(DriveStatus ended)
    {
        if(ended is not {ReadOnly:false,SourceKind:"device",DeviceWorkspace:not null,WorkspaceName:{} file,
            WorkspaceSha256:{} digest,ActiveReads:0,OpenReadHandles:0,Errors:0})
            throw new IOException("设备工作区已关闭，但没有可用的最终摘要。请保留原件。");
        RememberDevice(new(ended.WorkspaceGeneration==0?"空工作区卸载":$"卸载 · {ended.WorkspaceGeneration:N0} 次提交",file,
            ended.VolumeId,ended.Checkpoint,digest,DeviceWorkspaceReceipt.Capture(ended)));
        closing=false; // Do not dismiss a just-issued final receipt on window close.
        return digest;
    }

    void ReceiptSelected(object sender,SelectionChangedEventArgs e)
    {
        SavedDigest.Clear();
        SavedKey.Clear();
        SavedHistory.Visibility=Visibility.Collapsed;
        ReceiptOwner.Text="";
        CopySaved.Content="复制摘要";
        CopyKey.Content="复制接续凭据";
        KeyPurpose.Text="接续此版本时，还需这份凭据。";
        System.Windows.Automation.AutomationProperties.SetName(SavedKey,"本次卸载的接续凭据");
        ExportDevice.Visibility=ExportReceipt.Visibility=Visibility.Collapsed;
        switch(HistoryRows.SelectedItem)
        {
            case DeviceReceipt device:
                SavedDigest.Text=device.Sha256;
                ReceiptOwner.Text=$"卷  {device.Volume:D}    ·    SHA-256";
                if(device.Pair is {} pair)
                {
                    ExportDevice.Visibility=Visibility.Visible;
                    SavedKey.Text=pair.Encode();
                    KeyPurpose.Text="继续编辑时，一条设备回执可代替两项摘要。";
                    CopyKey.Content="复制设备回执";
                    System.Windows.Automation.AutomationProperties.SetName(SavedKey,"本次卸载的设备回执");
                    SavedHistory.Visibility=Visibility.Visible;
                }
                break;
            case ImageLog journal:
                SavedDigest.Text=journal.Digest;
                ReceiptOwner.Text=$"工作区 SHA-256    ·    底本 {Label(journal.Image)}    ·    卷 {journal.Volume:D}";
                break;
            case Publication image:
                SavedDigest.Text=image.Digest;
                if(image.Receipt!=null)ExportReceipt.Visibility=Visibility.Visible;
                ReceiptOwner.Text=image.WholeDisk?"完整磁盘镜像文件（.img）  ·  SHA-256":$"镜像卷  {image.Volume:D}    ·    SHA-256";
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
        try{Clipboard.SetText(digest);CopySaved.Content="已复制";}
        catch(System.Runtime.InteropServices.ExternalException){CopySaved.Content="重试复制";}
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
                throw new IOException("所选设备或盘符已变化，请重新核对。");
            await ConnectDeviceEdits(request,null);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    Task ConnectDeviceEdits(DriveRequest request,HomeDisk? disk)=>Run(async cancel=>
    {
        if(disk!=null)
        {
            await Populate(cancel);
            cancel.ThrowIfCancellationRequested();
            if(!ReferenceEquals(disk.Target,request.Device) || request.Letter is not char chosen ||
                CheckDeviceEdit(disk,chosen)!=chosen || request.Workspace==null || request.PartitionIndex==null)
                throw new IOException("选择已变化，请重新核对硬盘和本机文件。");
            EndHomeSelection();
        }
        Say(disk==null?"正在准备设备工作区，原盘保持只读…":"正在核对硬盘和本机文件，原盘保持只读…");
        var owner=running;
        bool complete=false;
        var progress=new Progress<string>(message=>
        {
            if(!complete && owner==running && !cancel.IsCancellationRequested)Say(Label(message));
        });
        DriveStatus status;
        try{status=await DriveController.StartAsync(request,cancel,progress);}
        catch
        {
            closing=false; // Leave an uncertain helper exit visible.
            throw;
        }
        finally{complete=true;}
        try
        {
            await Populate(CancellationToken.None);
            var row=Cards.Items.OfType<DriveCard>().SingleOrDefault(x=>x.Status.SessionId==status.SessionId);
            if(row==null || !DriveController.SameConnection(status,row.Status) || row.Status.DeviceWorkspace==null || row.Status.DeviceWorkspace!=status.DeviceWorkspace ||
                row.Status.HostPid!=status.HostPid || row.Status.Letter!=status.Letter ||
                row.Status.VolumeSerialNumber!=status.VolumeSerialNumber)
                throw new IOException("新盘符与已核对的设备工作区不符。");
            Cards.UpdateLayout();
            (Cards.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement)?.BringIntoView();
            if(disk!=null)
            {
                if(closing || cancel.IsCancellationRequested)
                {
                    closing=false;
                    Say($"{status.Letter}: 已连接，未打开资源管理器。请从下方打开或安全卸载。");
                    return;
                }
                await RevealChecked(row.Status,cancel);
                Say($"已请求打开 {status.Letter}:。改动只保存在电脑上。请在卸载后保存设备凭证。");
                return;
            }
            Say($"{status.Letter}: 已挂载设备工作区。改动只保存在 {Label(status.WorkspaceName!)}。"+
                "请在卸载后另存设备凭证。");
        }
        catch(Exception error)
        {
            closing=false;
            Say($"已收到 {status.Letter}: 连接确认，未能确认打开。请刷新后核对并保持硬盘连接。"+Display.Error(error),true);
        }
    });
}

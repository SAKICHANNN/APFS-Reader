using System.IO;
using System.Windows;
using System.Windows.Controls;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    async void EditHomeDiskClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || !Everyday || pendingRecovery!=null ||
            sender is not Button {DataContext:HomeDisk disk})return;
        try
        {
            var wizard=HomeDeviceDialog(disk);
            if(wizard.ShowDialog()!=true || wizard.Request is not {} request)return;
            if(!ReferenceEquals(request.Device,disk.Target) || !Everyday || pendingRecovery!=null)
                throw new IOException("所选硬盘已变化。请重新查找，不要移动本机文件。");
            await ConnectDeviceEdits(request,disk);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    char CheckDeviceEdit(HomeDisk disk,char? chosen=null)
    {
        if(!Everyday || !HomeDisks.Items.Cast<HomeDisk>().Any(x=>ReferenceEquals(x,disk)) ||
            !disk.Target.HasHardwareToken || disk.Target.Size is <=0 or >(16L<<40))
            throw new IOException("硬盘列表已变化，或这块硬盘暂不支持本机编辑。请重新查找。");
        disk.Target.Validate();
        if(MountRuntime.Version==null)
            throw new IOException("请先安装 WinFsp x64 和配套组件，再使用本机编辑。");
        var active=Cards.Items.OfType<DriveCard>().Select(c=>c.Status).ToArray();
        if(disk.Connected!=null || active.Any(s=>s.DeviceWorkspace?.PartitionId==disk.Target.PartitionId) ||
            homeSessions.Values.Any(pair=>pair.Request.Device?.Matches(disk.Target)==true))
            throw new IOException("这块硬盘已经打开。请先关闭文件并安全卸载，再重新查找。");
        char next=letters().FirstOrDefault(c=>c is >= 'D' and <= 'Z' && (chosen==null || c==chosen) &&
            !unverified.Contains(c) && !active.Any(v=>v.Letter==c));
        if(next==default)throw new IOException("没有可用的盘符，或原盘符已被占用。请刷新后重试。");
        return next;
    }

    internal DeviceWorkspaceDialog HomeDeviceDialog(HomeDisk disk)
    {
        char letter=CheckDeviceEdit(disk);
        var dialog=new DeviceWorkspaceDialog(disk.Target,letter,null,RememberDevice,guided:true){Owner=this};
        // Preserve disambiguation when two equally sized devices share a model.
        dialog.Source.Text=disk.Title+"  ·  "+disk.Subtitle;
        return dialog;
    }
}

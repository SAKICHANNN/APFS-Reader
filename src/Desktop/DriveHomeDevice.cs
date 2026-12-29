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
                throw new IOException(DriveText.EditSourceChanged);
            await ConnectDeviceEdits(request,disk,DriveController.StartAsync);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    char CheckDeviceEdit(HomeDisk disk,char? chosen=null)
    {
        if(!Everyday || !HomeDisks.Items.Cast<HomeDisk>().Any(x=>ReferenceEquals(x,disk)) ||
            !disk.Target.HasHardwareToken || disk.Target.Size is <=0 or >(16L<<40))
            throw new IOException(DriveText.EditUnavailable);
        disk.Target.Validate();
        if(MountRuntime.Version==null)
            throw new IOException(DriveText.EditNeedsWinFsp);
        var active=Cards.Items.OfType<DriveCard>().Select(c=>c.Status).ToArray();
        if(disk.Connected!=null || active.Any(s=>s.DeviceWorkspace?.PartitionId==disk.Target.PartitionId) ||
            homeSessions.Values.Any(pair=>pair.Request.Device?.Matches(disk.Target)==true))
            throw new IOException(DriveText.DiskInUse);
        char next=letters().FirstOrDefault(c=>c is >= 'D' and <= 'Z' && (chosen==null || c==chosen) &&
            !unverified.Contains(c) && !active.Any(v=>v.Letter==c));
        if(next==default)throw new IOException(DriveText.LetterUnavailable);
        return next;
    }

    internal DeviceWorkspaceDialog HomeDeviceDialog(HomeDisk disk)
    {
        char letter=CheckDeviceEdit(disk);
        var dialog=new DeviceWorkspaceDialog(disk.Target,letter,null,RememberDevice,guided:true,recent:RecentEdits){Owner=this};
        // Preserve disambiguation when two equally sized devices share a model.
        dialog.Source.Text=disk.Title+"  ·  "+disk.Subtitle;
        return dialog;
    }
}

using System.Windows;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class DriveCenter
{
    internal CopyDriveDialog CopyDialog()
    {
        string? original=!Everyday && LocalChanges.IsChecked!=true &&
            Sources.SelectedItem is DriveChoice{Review:false,Request:{Images:[string path],
                Device:null,Demo:false,Snapshot:null,Checkpoint:null}} &&
            (path.EndsWith(".apfs",StringComparison.OrdinalIgnoreCase) ||
             path.EndsWith(".img",StringComparison.OrdinalIgnoreCase))?path:null;
        var active=Cards.Items.OfType<DriveCard>().Select(c=>c.Status).ToArray();
        var volumes=active.SelectMany(s=>new[]{s.VolumeId,s.NativeVolumeId??Guid.Empty});
        var available=Letters.Items.OfType<string>().Where(s=>s.Length==2 &&
            !unverified.Contains(s[0]) && active.All(a=>a.Letter!=s[0])).Select(s=>s[0]);
        return new CopyDriveDialog(original,available,Everyday?null:SelectedLetter(),volumes,
            image=>editedCopies.GetValueOrDefault(image),MountRuntime.Version!=null);
    }

    async void EditCopyClick(object sender,RoutedEventArgs e)
    {
        if(running!=null || closing || pendingRecovery!=null)return;
        try
        {
            var dialog=CopyDialog();
            dialog.Owner=this;
            if(dialog.ShowDialog()!=true || dialog.Plan is not {} plan || dialog.SelectedLetter is not char letter ||
                running!=null || closing || pendingRecovery!=null)return;
            await WatchNativeOpening(letter,true,true,
                (cancel,progress)=>NativeVolumes.StartCopyAsync(plan,letter,cancel,progress),
                (drive,cancel)=>ConfirmNative(drive,letter,plan.Destination,plan.Image,null,null,plan.SourceSha256,cancel));
        }
        catch(Exception ex){Say(Display.Error(ex),true);}
    }
}

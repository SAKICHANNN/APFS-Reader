using System.IO;
using System.Windows;
using Apfs.Reader;

namespace Apfs.Desktop;

public partial class DeviceWorkspaceDialog
{
    sealed record EarlierCopy(DeviceHistoryRequest Source,string Path,WorkspaceVersion Version,long Revision);
    EarlierCopy? chosenCopy;
    HistoryDialog? reviewing;

    void OfferVersions()
    {
        if(ops.History!=null && Paired && chosenCopy==null && DeviceCode.Text.Length>0 &&
            !Running && !closed && letter!=null && reviewing==null)
            Versions.Visibility=Visibility.Visible;
    }

    DeviceHistoryRequest HistorySource()
    {
        if(!Paired || closed || Running || chosenCopy!=null || Selected is not {} volume)
            throw new IOException(HistoryText.Changed);
        // Includes checking whether a shortcut still belongs to this window.
        _=guided?GuideRequest(volume):Attachment(volume);
        return new(volume,DeviceWorkspaceReceipt.Parse(DeviceCode.Text),IndexFile.Text,LogFile.Text);
    }

    void VersionsClick(object sender,RoutedEventArgs e)=>ReviewHistory(dialog=>dialog.ShowDialog());

    internal void ReviewHistory(Action<HistoryDialog> show)
    {
        if(reviewing!=null || !Versions.IsVisible || !Versions.IsEnabled || ops.History==null)return;
        try
        {
            var source=HistorySource();
            long revision=editVersion;
            bool Current()
            {
                if(closed || Running || editVersion!=revision || !Paired || Selected!=source.Volume ||
                    IndexFile.Text!=source.PartitionIndex || LogFile.Text!=source.Workspace ||
                    DeviceCode.Text!=source.Receipt.Encode())return false;
                try{_=HistorySource();return true;}
                catch(Exception error) when(error is IOException or ArgumentException or InvalidDataException){return false;}
            }
            Acknowledge.IsChecked=false;
            var dialog=new HistoryDialog(source,ops.History,Current){Owner=this};
            reviewing=dialog;
            try{show(dialog);}
            finally{reviewing=null;}
            if(dialog.Result is not {} path || dialog.Selection is not {} version)return;
            if(!DeviceHistoryOperations.Matches(source,version.Generation,version))
                throw new IOException(HistoryText.Changed);
            // A verified copy is useful even if the user elects to leave the
            // original selected. It is not a receipt for a verified disconnect.
            remember(new(HistoryText.Version(version.Generation),Path.GetFileName(path),source.Volume.VolumeId,
                source.Volume.Checkpoint,version.TargetSha256));
            if(!dialog.ChoseDeviceCopy || !Current())
            {
                bool same=Current();
                Say(same?HistoryText.KeptSelection:SetupText.SavedElsewhere,!same);
                return;
            }
            if(path.Equals(source.Workspace,StringComparison.OrdinalIgnoreCase) || letter is not char drive)
                throw new IOException(HistoryText.Changed);
            _=source.Volume.Attach(device,drive,source.PartitionIndex,source.Receipt.IndexSha256,
                path,false,version.TargetSha256);
            Change(()=>
            {
                LogFile.Text=path;
                if(guided)chosenCopy=new(source,path,version,editVersion);
                else
                {
                    UsePair.IsChecked=false;
                    IndexDigest.Text=source.Receipt.IndexSha256;
                    LogDigest.Text=version.TargetSha256;
                }
            });
            LogFile.Focus();
            LogFile.BringIntoView();
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    DriveRequest CheckChosenCopy(DeviceVolume volume,char drive,EarlierCopy copy)
    {
        var source=copy.Source;
        if(GuideMode.SelectedIndex!=1 || copy.Revision!=editVersion || source.Volume!=volume ||
            !source.Receipt.Matches(device,volume) || IndexFile.Text!=source.PartitionIndex ||
            copy.Path!=LogFile.Text || DeviceCode.Text.Length!=0 || loadedName!=null || fromWindow!=null ||
            !DeviceHistoryOperations.Matches(source,copy.Version.Generation,copy.Version))
            throw new IOException(HistoryText.Changed);
        return volume.Attach(device,drive,source.PartitionIndex,source.Receipt.IndexSha256,
            copy.Path,false,copy.Version.TargetSha256);
    }
}

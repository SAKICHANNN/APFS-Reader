using System.IO;
using System.Windows;
using Apfs.Reader;
using Microsoft.Win32;

namespace Apfs.Desktop;

public partial class DeviceWorkspaceDialog
{
    string? alternateIndex;
    string GuideIndex(DeviceVolume volume)
    {
        string companion=DeviceWorkspaces.CompanionIndex(volume.VolumeId,LogFile.Text);
        if(alternateIndex==null)return companion;
        if(GuideMode.SelectedIndex!=1 || prepared!=null || fromWindow!=null)
            throw new IOException(SetupText.DeviceChanged);
        Session.ValidatePartitionIndexRequest(volume.VolumeId,alternateIndex);
        return alternateIndex;
    }

    bool MayChooseIndex=>guided && !closed && !Running && reviewing==null && prepared==null &&
        chosenCopy==null && fromWindow==null && GuideMode.SelectedIndex==1 && Selected!=null &&
        LogFile.Text.Length>0 && IndexFile.Text.Length>0;

    void OtherIndexClick(object sender,RoutedEventArgs e)
    {
        if(!MayChooseIndex)return;
        try
        {
            long version=editVersion;
            var picker=new OpenFileDialog{Title=SetupText.SelectIndex,Filter=SetupText.IndexFilter+".apfsidx",
                AddToRecent=false,DereferenceLinks=false,CheckFileExists=true,Multiselect=false};
            if(picker.ShowDialog(this)!=true || closed)return;
            if(editVersion!=version)throw new IOException(SetupText.DeviceChanged);
            ChooseGuideIndex(picker.FileName);
        }
        catch(Exception error){Say(Display.Error(error),true);}
    }

    // No directory search. A different index always invalidates the receipt
    // and consent, even if the new file has the same leaf name.
    internal void ChooseGuideIndex(string path)
    {
        if(!MayChooseIndex || Selected is not {} volume)return;
        Change(()=>{});
        Session.ValidatePartitionIndexRequest(volume.VolumeId,path);
        string companion=DeviceWorkspaces.CompanionIndex(volume.VolumeId,LogFile.Text);
        if(path!=companion)Change(()=>alternateIndex=path);
        PickCode.Focus();
        PickCode.BringIntoView();
    }
}

using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task RecentDeviceWindows(string run,DriveStatus ended,Target target,
        DeviceVolume selected,DeviceDialogOperations ops,string older)
    {
        bool initial=UiLanguage.English;
        try
        {
            foreach(bool english in new[]{false,true})
            {
                string lang=english?"en":"zh";
                UiLanguage.Start(["--lang",lang],CultureInfo.CurrentUICulture);
                var volume=selected with{Name=english?"Archive":"摄影存档"};
                var moved=target with{DiskNumber=9};
                string log=Path.Combine(Root,"scratch",english?"Studio.apfswork":"现场剪辑.apfswork");
                string index=english?Path.Combine(Root,"scratch","Other","Source.apfsidx"):
                    DeviceWorkspaces.CompanionIndex(volume.VolumeId,log);
                var end=ended with{WorkspaceName=Path.GetFileName(log),VolumeName=volume.Name};
                var receipt=DeviceWorkspaceReceipt.Capture(end);
                var request=receipt.Reopen(target,volume.VolumeId,end.Letter,index,log);
                var manager=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),letters:()=>['U'])
                {
                    ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                    Left=-32000,Top=-32000,Width=700,Height=600
                };
                manager.ShowHome(true);
                var history=manager.RecentEdits;
                int scans=0;
                var api=ops with
                {
                    Volumes=(_,_)=>
                    {
                        scans++;
                        return Task.FromResult<IReadOnlyList<DeviceVolume>>([volume,volume with{VolumeId=Guid.NewGuid()}]);
                    },
                    Capture=(_,_,_,_)=>throw new Exception("a shortcut cannot start an index capture")
                };
                try
                {
                    manager.Show();
                    await Until(()=>manager.Actions.IsEnabled && manager.RefreshStamp.Text.Length>0,"manager ready");
                    var active=end with{WorkspaceSha256=null};
                    Need(history.Started(request,active),"bind previous request");
                    manager.ShowInventory([active],[]);
                    manager.RecordDeviceEnd(end);
                    manager.ShowInventory([],[]);
                    Need(history.Recall(moved,volume,out var previous,out var used)!=null && previous==log && used==index,"closed edit retained");
                    foreach(bool revoke in new[]{true,false})
                    {
                        var d=new DeviceWorkspaceDialog(moved,'U',null,manager.RememberDevice,api,guided:true,recent:history)
                        {
                            ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                            Left=-32000,Top=-32000,Width=english?640:530,Height=english?695:608
                        };
                        Task? sequence=null;
                        async Task UseShortcut()
                        {
                            try
                            {
                                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                                Need(!d.UseRecent.IsVisible && d.LogFile.Text=="","no path before reading the current disk");
                                Click(d.ReadVolumes);
                                await Until(()=>!d.Running,"synthetic volume read");
                                Need(!d.UseRecent.IsVisible && d.Volumes.SelectedIndex<0,"no automatic selection");
                                d.Volumes.SelectedIndex=1;
                                Need(!d.UseRecent.IsVisible && d.DeviceCode.Text=="","same label cannot select a shortcut");
                                d.Volumes.SelectedIndex=0;
                                d.UpdateLayout();
                                Need(d.UseRecent.IsVisible && d.UseRecent.Focusable && d.UseRecent.ActualWidth>60 &&
                                    AutomationProperties.GetAutomationId(d.UseRecent)=="UseRecentDeviceEdits" &&
                                    d.UseRecent.Content as string==(english?"Resume last edits":"继续上次编辑") &&
                                    d.LogFile.Text=="" && !d.Apply.IsEnabled,"explicit keyboard-accessible choice");
                                if(!revoke)await CenterSnap(d,Path.Combine(run,"resume-option-"+lang));
                                Click(d.UseRecent);
                                Need(!d.UseRecent.IsVisible && d.LogFile.Text==log && d.IndexFile.Text==index &&
                                    d.DeviceCode.Text==receipt.Encode() && d.CodeLoaded.IsVisible &&
                                    d.CodeLabel.Text==SetupText.RecentReceipt && !d.DeviceCode.IsVisible &&
                                    !d.OtherIndex.IsVisible && (!english || d.GuideFiles.Text.Contains(index)) &&
                                    d.Request==null && d.Acknowledge.IsEnabled && !d.Apply.IsEnabled &&
                                    d.GuideMode.SelectedIndex==1,"no opening before new consent");
                                if(revoke)
                                {
                                    d.Acknowledge.IsChecked=true;
                                    manager.ShowInventory([active],[]);
                                    Click(d.Apply);
                                    Need(d.Request==null && d.IsVisible && !d.Apply.IsEnabled && !d.Acknowledge.IsEnabled &&
                                        d.DeviceCode.Text=="" && !d.CodeLoaded.IsVisible,"replacement invalidates pending suggestion");
                                    return;
                                }
                                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                                d.UpdateLayout();
                                double Top(FrameworkElement field)=>field.TranslatePoint(new Point(),d.Viewport).Y;
                                Need(Top(d.LogFile)>=0 && Top(d.Acknowledge)+d.Acknowledge.ActualHeight<=
                                    d.Viewport.ViewportHeight-6 && d.Viewport.ScrollableWidth==0,
                                    "file and fresh consent visible without additional scrolling");
                                await CenterSnap(d,Path.Combine(run,"resume-filled-"+lang));
                                d.Acknowledge.IsChecked=true;
                                d.LogFile.Text=log+".another.apfswork";
                                Need(d.DeviceCode.Text=="" && !d.UseRecent.IsVisible && !d.Apply.IsEnabled &&
                                    d.Acknowledge.IsChecked!=true && !d.CodeLoaded.IsVisible,"path edits reset the receipt");
                                d.LogFile.Clear();
                                Click(d.UseRecent);
                                await d.LoadDeviceReceipt(older);
                                Need(!d.CodeLoaded.IsVisible && d.DeviceCode.Text=="" && !d.Apply.IsEnabled,
                                    "unrelated manual receipt cannot leave the suggestion in use");
                                d.LogFile.Clear();
                                Click(d.UseRecent);
                                d.Acknowledge.IsChecked=true;
                                d.Volumes.SelectedIndex=1;
                                Need(!d.UseRecent.IsVisible && d.LogFile.Text=="" && d.DeviceCode.Text=="" &&
                                    !d.Apply.IsEnabled && d.Acknowledge.IsChecked!=true,"volume selection revokes all fields");
                                d.Volumes.SelectedIndex=0;
                                Click(d.UseRecent);
                                d.Acknowledge.IsChecked=true;
                                Click(d.Apply);
                            }
                            finally{if(d.IsVisible)d.Close();}
                        }
                        d.Loaded+=(_,_)=>sequence=UseShortcut();
                        var result=d.ShowDialog();
                        await (sequence??throw new Exception("missing modal"));
                        if(revoke)
                        {
                            Need(result!=true && d.Request==null && history.Started(request,active),"no stale request");
                            manager.RecordDeviceEnd(end);
                        }
                        else
                            Need(result==true && d.Request is {CheckSpace:true,CreateWorkspace:false,Letter:'U'} r &&
                                ReferenceEquals(r.Device,moved) && r.Workspace==log && r.PartitionIndex==index &&
                                r.ExpectedIndex==receipt.IndexSha256 && r.ExpectedWorkspace==receipt.WorkspaceSha256 &&
                                r.Volume==volume.VolumeId && r.Checkpoint==volume.Checkpoint && scans==2,
                                "return current selection and exact receipt without dispatch");
                    }
                    manager.Close();
                    Need(manager.IsVisible && manager.ReviewingReceipts && manager.PendingNames.Length>0 &&
                        history.Recall(target,volume,out var during,out var same)?.Encode()==receipt.Encode() &&
                        during==log && same==index,
                        "the shortcut never suppresses saving a separate receipt");
                }
                finally
                {
                    if(manager.IsVisible && !manager.ReviewingReceipts)manager.Close();
                    if(manager.ReviewingReceipts && manager.IsVisible)Click(manager.ExitWithout);
                }
                Need(history.Recall(target,volume,out var gone,out var prior)==null && gone=="" && prior=="","closed manager drops remembered paths");
            }
        }
        finally{UiLanguage.Start(["--lang",initial?"en":"zh"],CultureInfo.CurrentUICulture);}
        Console.WriteLine("PASS  same-window device shortcuts, in-flight replacement and fresh consent in both languages");
    }
}

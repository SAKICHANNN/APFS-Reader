using System.IO;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task WorkspaceCloseChecks(string root,DriveStatus end)
    {
        var next=end with{WorkspaceSha256=new('D',64),SessionId=Guid.NewGuid(),WorkspaceGeneration=2,WorkspaceBytes=20480};
        foreach(string lang in new[]{"en","zh"})
        {
            UiLanguage.Start(["--lang",lang],CultureInfo.CurrentUICulture);
            var folder=Directory.CreateDirectory(Path.Combine(root,"review-"+lang));
            string At(string file)=>Path.Combine(folder.FullName,file);
            async Task<DriveCenter> Manager()
            {
                var w=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),letters:()=>['U'])
                {
                    ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                    Left=-32000,Top=-32000,Width=710,Height=510
                };
                w.ShowHome(true);
                w.Show();
                await Until(()=>w.Actions.IsEnabled && w.RefreshStamp.Text.Length>0,"exit check manager");
                return w;
            }
            var w=await Manager();
            w.RememberImageLog(end);
            w.RememberImageLog(end with{SessionId=Guid.NewGuid()});
            w.RememberImageLog(next);
            w.HistoryRows.SelectedIndex=2;
            w.SavedDigest.Text=new string('F',64);
            w.Close();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            w.UpdateLayout();
            var names=w.PendingNames;
            Need(w.ReviewingReceipts && w.IsVisible && names.Length==2 &&
                names[0].Contains("-0002-DDDDDDDD ") && names[1].Contains("-0001-BBBBBBBB ") &&
                names.All(n=>Path.GetFileName(n)==n && n.EndsWith(".apfscheck")) &&
                w.ExitHint.Text==DriveText.KeepWorkspaceChecks && !folder.GetFiles().Any(),
                "offer clean checks once, never use the displayed digest or write without permission");
            await CenterSnap(w,"local-"+lang+"-exit");
            w.Close();
            Need(w.ReviewingReceipts && names.SequenceEqual(w.PendingNames) && w.IsVisible,
                "a second close does not bypass review");
            Click(w.ExitBack);
            Need(w.ManagerSurface.IsVisible && !w.ReviewingReceipts && w.HistoryRows.SelectedIndex==2,
                "back keeps history and selection");
            w.Close();
            names=w.PendingNames;
            byte[] marker=[0x53,0x41,0x46,0x45];
            using(var existing=new FileStream(At(names[1]),FileMode.CreateNew,FileAccess.Write,FileShare.None))
                existing.Write(marker);
            await w.SaveBeforeClose(folder.FullName);
            Need(w.IsVisible && w.ReviewingReceipts && w.PendingNames.Length==1 &&
                w.ExitNotice.Text.Contains(DriveText.SavedCount(1)) && w.ExitSave.IsEnabled &&
                ImageWorkspaceReceipt.Load(At(names[0])).WorkspaceSha256==next.WorkspaceSha256 &&
                File.ReadAllBytes(At(names[1])).SequenceEqual(marker),
                "partial failure preserves the existing file and the completed check");
            string retry=w.PendingNames[0];
            Need(retry!=names[1] && retry.Contains("-0001-BBBBBBBB "),"retry only the older unsaved revision");
            await w.SaveBeforeClose(folder.FullName);
            Need(!w.IsVisible && ImageWorkspaceReceipt.Load(At(retry)).WorkspaceSha256==end.WorkspaceSha256 &&
                File.ReadAllBytes(At(names[1])).SequenceEqual(marker) && folder.GetFiles().Length==3,
                "verified retry and close");
            var manual=await Manager();
            manual.RememberImageLog(end);
            await manual.SaveImageCheck(manual.SelectedImageCheck!,At("manual.apfscheck"));
            manual.RememberImageLog(end with{SessionId=Guid.NewGuid()});
            manual.Close();
            Need(!manual.IsVisible && folder.GetFiles().Length==4,"no reminder for an identical exported check");
            var changed=await Manager();
            changed.RememberImageLog(end);
            changed.Close();
            changed.RememberImageLog(next);
            await changed.SaveBeforeClose(folder.FullName);
            Need(changed.IsVisible && changed.PendingNames.Length==2 && changed.ExitNotice.Text==DriveText.VerifyDestination,
                "confirm a changed list before writing");
            Click(changed.ExitWithout);
            Need(!changed.IsVisible && folder.GetFiles().Length==4,"dismissal creates no hidden records");
            var mixed=await Manager();
            var device=DeviceWorkspaceReceipt.Parse(DeviceCode);
            mixed.RememberDevice(new("Device","Studio.apfswork",device.VolumeId,device.Checkpoint,
                device.WorkspaceSha256,device));
            mixed.RememberImageLog(end);
            mixed.Close();
            var batch=mixed.PendingNames;
            Need(batch.Length==2 && batch[0].EndsWith(".apfscheck") && batch[1].EndsWith(".apfsdevice") &&
                mixed.ExitWithout.Content.ToString()==DriveText.SkipRecords,"mixed records stay distinct");
            await mixed.SaveBeforeClose(folder.FullName);
            Need(!mixed.IsVisible && ImageWorkspaceReceipt.Load(At(batch[0])).WorkspaceSha256==end.WorkspaceSha256 &&
                DeviceWorkspaceReceipt.Load(At(batch[1])).Encode()==DeviceCode && folder.GetFiles().Length==6,
                "mixed records verified independently");
        }
        Console.WriteLine("PASS  bilingual exit review, deduplication, saved prefix, collision, retry and changed records");
    }
}

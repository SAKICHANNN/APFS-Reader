using System.Globalization;
using System.IO;
using System.Windows;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task EnglishDeviceReceipts(string run,DriveStatus ended,Target target,
        DeviceVolume selected,DeviceDialogOperations ops,string older)
    {
        bool english=UiLanguage.English;
        UiLanguage.Start(["--lang","en"],CultureInfo.CurrentUICulture);
        try
        {
            string path=Path.Combine(Root,"scratch",run+"-en.apfsdevice");
            const string name="Studio.apfswork";
            var manager=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),letters:()=>['U'])
            {
                ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                Left=-32000,Top=-32000,Width=720,Height=565
            };
            manager.ShowHome(true);
            try
            {
                manager.Show();
                await Until(()=>manager.Actions.IsEnabled && manager.RefreshStamp.Text.Length>0,"empty test list");
                manager.RecordDeviceEnd(ended with{WorkspaceName=name});
                manager.UpdateLayout();
                Need(manager.HomeSaved.IsVisible && manager.HomeExport.Content as string=="Save device receipt" &&
                    manager.HomeSavedTitle.Text=="Edits saved on this PC  ·  "+name &&
                    manager.HomeSavedHint.Text.StartsWith("Save the device receipt before closing.") &&
                    manager.HistoryPanel.Header as string=="Details and saved receipts  ·  1" &&
                    DriveText.DeviceReceiptFilter=="APFS device receipt|*.apfsdevice" &&
                    DriveText.DeviceReceiptLocation.Contains("trusted location"),"explain how to keep edits on this PC");
                await CenterSnap(manager,Path.Combine(run,"device-receipt-en"));
                var saved=manager.SelectedDeviceReceipt!;
                await manager.ExportDeviceReceipt(saved,path);
                Need(DeviceWorkspaceReceipt.Load(path).Encode()==saved.Encode() &&
                    manager.Notice.Text.StartsWith("Device receipt saved and checked.") &&
                    manager.HomeSavedHint.Text==manager.Notice.Text &&
                    manager.HomeExport.Content as string=="Save another copy","verify before showing saved status");
            }
            finally{manager.Close();}

            var edit=new DeviceWorkspaceDialog(target,'U',selected with{Name="Studio"},_=>throw new IOException(),
                ops,guided:true)
            {
                ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                Left=-32000,Top=-32000,Width=660,Height=700
            };
            try
            {
                edit.Show();
                edit.GuideMode.SelectedIndex=1;
                edit.LogFile.Text=Path.Combine(Root,"scratch",name);
                await edit.LoadDeviceReceipt(path);
                Need(edit.CodeLoaded.IsVisible && edit.DeviceCode.Text.Length==DeviceWorkspaceReceipt.Length &&
                    !edit.Apply.IsEnabled && edit.Acknowledge.IsEnabled,"receipt alone cannot authorize access");
                edit.Acknowledge.IsChecked=true;
                Need(edit.Apply.IsEnabled,"accept independently");
                await edit.LoadDeviceReceipt(older);
                Need(!edit.Apply.IsEnabled && edit.Acknowledge.IsChecked!=true && edit.DeviceCode.Text=="" &&
                    edit.Message.Text.Contains("does not match") && edit.Request==null,
                    "wrong version resets permission and explains why");
                await CenterSnap(edit,Path.Combine(run,"wrong-receipt-en"));
            }
            finally{edit.Close();}
            Console.WriteLine("PASS  English device receipts, save and reopen, old version revokes consent");
        }
        finally{UiLanguage.Start(["--lang",english?"en":"zh"],CultureInfo.CurrentUICulture);}
    }
}

using System.IO;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task LocalFileStartup()
    {
        // These names are deliberately absent. Launch selection must
        // neither require the file to exist nor inspect a physical disk.
        string path=Path.GetFullPath(Path.Combine("artifacts","scratch","未打开 "+Guid.NewGuid().ToString("N")+".apfswork"));
        string starter=LocalDrives.StarterPath(path);
        string other=Path.Combine(Path.GetDirectoryName(path)!,"Other.apfswork");
        string record=Path.ChangeExtension(path,".apfscheck");
        static DataObject Files(params string[] paths)
        {
            var data=new DataObject();
            data.SetData(DataFormats.FileDrop,paths,false);
            return data;
        }
        foreach(string[] choice in new string[][]{[path],[starter],[starter,path],[path,starter]})
        {
            Need(DesktopWindows.Handles(choice) && DriveCenter.LocalFileChoice(choice)==(choice.Length==1?choice[0]:path),
                "one file or an exact pair");
            var data=Files(choice);
            var selected=DriveCenter.DroppedLocalFiles(data,DragDropEffects.Copy|DragDropEffects.Move);
            Need(selected!=null && selected.SequenceEqual(choice) && !ReferenceEquals(choice,selected) &&
                DriveCenter.DroppedLocalFiles(data,DragDropEffects.Move)==null,"do not accept a move");
        }
        foreach(string[] bad in new string[][]{[other,starter],[path,path],[starter,starter],[path,record],[record],
            [starter,path,record],[path+".lnk"],[path+":notes"],["relative.apfswork"],
            [@"\\server\share\items.apfswork"],[Path.Combine(Path.GetDirectoryName(path)!,"NUL.apfswork")],
            ["--image",starter],["--index",path]})
            Need(!DesktopWindows.Handles(bad) && DriveCenter.DroppedLocalFiles(Files(bad),DragDropEffects.Copy)==null,
                "unrelated paths cannot become a local pair");
        Need(DriveCenter.DroppedLocalFiles(new DataObject(DataFormats.Text,path),DragDropEffects.Copy)==null,
            "plain text is never treated as a local file");
        var offers=new List<(string File,bool Starter,bool Pending)>();
        var wait=new TaskCompletionSource<IReadOnlyList<DriveStatus>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int polls=0;
        DriveCenter Manager()=>new(list:token=>
        {
            polls++;
            return wait.Task.WaitAsync(token);
        },letters:()=>['T'])
        {
            ShowActivated=false,ShowInTaskbar=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000,
            ChooseLocalFile=dialog=>
            {
                offers.Add((dialog.FullPath.Text,dialog.Fixed.Visibility==Visibility.Visible,
                    dialog.FullPath.IsReadOnly && dialog.Plan==null && dialog.CopySource==null && dialog.ViewSource==null &&
                    dialog.Confirm.IsChecked==false && !dialog.Apply.IsEnabled && dialog.Pick.Visibility==Visibility.Collapsed));
                dialog.Close();
                return false;
            }
        };
        var hosts=new List<DriveCenter>();
        var windows=new DesktopWindows(app,()=>
        {
            var manager=Manager();
            hosts.Add(manager);
            return manager;
        },()=>throw new InvalidOperationException("Unexpected browser launch"));
        windows.Start([path]);
        var home=hosts.Single();
        await Until(()=>polls==1 && !home.Actions.IsEnabled,"initial manager inventory");
        await home.OfferLocalFiles([starter]);
        Need(offers.Count==0,"no startup or queued drop before inventory");
        wait.SetResult([]);
        await Until(()=>offers.Count==1,"workspace launch reaches file choice");
        Need(home.Everyday && offers.Single()==(path,false,true),"no silent preview or edit on launch");
        await home.OfferLocalFiles([starter]);
        await home.OfferLocalFiles([starter,path]);
        Need(offers.Count==3 && offers[1]==(path,true,true) && offers[2]==(path,false,true),
            "starter alternative only when explicitly chosen alone");
        await home.OfferLocalFiles([record]);
        Need(offers.Count==3 && home.Notice.Text==LocalDriveText.DropHelp,"no implicit trust in dropped check");
        home.ShowHome(false);
        await home.OfferLocalFiles([path]);
        Need(offers.Count==3 && !home.Everyday,"do not interrupt advanced tools");
        home.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        wait=new(TaskCreationOptions.RunContinuationsAsynchronously);
        windows.Start([starter]);
        var pending=hosts.Last();
        await Until(()=>polls==2 && !pending.Actions.IsEnabled,"startup can be canceled");
        pending.Close();
        await Until(()=>!pending.IsVisible,"cancel while opening");
        wait.TrySetResult([]);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(offers.Count==3 && polls==2,"never show a late prompt after close");
        Console.WriteLine("PASS  local file handoff, drag/drop choices, busy windows and cancellation without opening a drive");
    }
}

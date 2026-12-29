using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // A receipt from the preceding real Windows drive test and one independent
    // device vector. No physical discovery, shell, clipboard or file dialog.
    static async Task ExitReceiptChecks(DriveStatus saved,string run)
    {
        const string DeviceCode="APFS-DEVICE-1.RDF8CQEBECAwQJkRqqq7u8zMAAAABwAAAAAAQAAA3q2-7zQhESIzRBD9LrM1AAAAAAAAAAAUDx4tPEtaaXiHaVpLPC0eDwAAAAAAAAASqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqrMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzOGkue8N_jEV8_c8gq6tkDHMON0e8A0Cfu7P5dLTIfL1";
        var pair=DeviceWorkspaceReceipt.Parse(DeviceCode);
        string directory=Path.Combine(Root,"scratch",run+"-close");
        Need(!Directory.Exists(directory) && !File.Exists(directory),"unused receipt directory");
        Directory.CreateDirectory(directory);
        string[] Contents()=>Directory.GetFileSystemEntries(directory).Order(StringComparer.Ordinal).ToArray();
        string At(string file)=>Path.Combine(directory,file);
        async Task<DriveCenter> Manager()
        {
            var w=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),letters:()=>['U'])
            {
                ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                Left=-32000,Top=-32000,Width=875,Height=715
            };
            w.ShowHome(true);
            w.Show();
            await Until(()=>w.Actions.IsEnabled && w.RefreshStamp.Text.Length>0,"test manager ready");
            return w;
        }
        void AddDevice(DriveCenter w)=>w.RememberDevice(new("卸载","摄影存档.apfswork",
            pair.VolumeId,pair.Checkpoint,pair.WorkspaceSha256,pair));

        var window=await Manager();
        window.RememberPublication(saved);
        window.RememberDevice(new("核对索引","仅索引.apfsidx",Guid.NewGuid(),2,new('1',64)));
        AddDevice(window);
        window.HistoryRows.SelectedIndex=1;
        window.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        Need(window.ReviewingReceipts && window.IsVisible && !window.ManagerSurface.IsVisible &&
            window.ExitPane.IsVisible && window.PendingNames.Length==2 && window.ExitTitle.Text.Contains("2 份"),
            "shutdown intercepted independently of the selected loose digest");
        var names=window.PendingNames;
        Need(names.Distinct().Count()==2 && names.All(n=>Path.GetFileName(n)==n) &&
            names[0].EndsWith(".apfsdevice",StringComparison.Ordinal) && names[1].EndsWith(".apfsreceipt",StringComparison.Ordinal),
            "literal output names in displayed order");
        await CenterSnap(window,Path.Combine(run,"before-close"));
        window.Close();
        Need(window.IsVisible && names.SequenceEqual(window.PendingNames) && !Contents().Any(),"close twice does not bypass");
        Click(window.ExitBack);
        Need(!window.ReviewingReceipts && window.ManagerSurface.IsVisible && window.HistoryRows.SelectedIndex==1 &&
            !Contents().Any(),"return without losing selection");
        window.ShowHome(false);
        window.Width=710;window.Height=490;
        window.Close();
        window.RecoveryContrast(true);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
        foreach(var action in new[]{window.ExitBack,window.ExitWithout,window.ExitSave})
        {
            var point=action.TranslatePoint(new(),window.ExitPane);
            Need(action.IsVisible && action.IsEnabled && action.Focusable && action.ActualWidth>=48 &&
                point.X>=0 && point.X+action.ActualWidth<=window.ExitPane.ActualWidth+1 &&
                AutomationProperties.GetAutomationId(action).Length>0,"keyboard and accessible actions "+action.Name);
        }
        await CenterSnap(window,Path.Combine(run,"close-small-contrast"));
        window.RecoveryContrast(false);
        window.Width=875;window.Height=715;
        names=window.PendingNames;
        byte[] sentinel=[0x53,0x41,0x46,0x45];
        using(var existing=new FileStream(At(names[1]),FileMode.CreateNew,FileAccess.Write,FileShare.None))existing.Write(sentinel);
        await window.SaveBeforeClose(directory);
        Need(window.IsVisible && window.ReviewingReceipts && window.PendingNames.Length==1 &&
            window.PendingNames[0].EndsWith(".apfsreceipt",StringComparison.Ordinal) &&
            window.ExitNotice.Text.Contains("已保存 1 份") && window.ExitNotice.Text.Contains("未覆盖") && window.ExitSave.IsEnabled &&
            DeviceWorkspaceReceipt.Load(At(names[0])).Encode()==DeviceCode &&
            File.ReadAllBytes(At(names[1])).SequenceEqual(sentinel) && Contents().Length==2,
            "partial success keeps all verified data and does not overwrite");
        await CenterSnap(window,Path.Combine(run,"close-retry"));
        var second=window.PendingNames.Single();
        Need(second!=names[1],"collision retry uses a fresh name");
        await window.SaveBeforeClose(directory);
        Need(!window.IsVisible && Contents().Length==3 && NativeVolumeReceipt.Load(At(second)).Sha256==saved.NativeDiskSha256 &&
            File.ReadAllBytes(At(names[1])).SequenceEqual(sentinel) &&
            DeviceWorkspaceReceipt.Load(At(names[0])).Encode()==DeviceCode,"retry only remaining and exit");
        var again=await Manager();
        again.RememberPublication(saved);
        again.Close();
        AddDevice(again);
        await again.SaveBeforeClose(directory);
        Need(again.PendingNames.Length==2 && again.ExitNotice.Text.Contains("已变化") && Contents().Length==3,
            "do not apply earlier confirmation to changed records");
        Click(again.ExitWithout);
        Need(!again.IsVisible && Contents().Length==3,"explicit dismissal writes no files");
        var idle=await Manager();
        idle.RememberPublication(saved);
        await idle.ExportVolumeReceipt(idle.SelectedReceipt!,At("手动.apfsreceipt"));
        idle.Close();
        Need(!idle.IsVisible && Contents().Length==4,"manual export avoids a second reminder");
        var cancel=await Manager();
        for(int i=0;i<12;i++)AddDevice(cancel);
        cancel.Close();
        var work=cancel.SaveBeforeClose(directory);
        if(!work.IsCompleted)
        {
            Need(!cancel.ExitWithout.IsEnabled && !cancel.ExitSave.IsEnabled,"no conflicting action during save");
            cancel.Close();
            Need(cancel.IsVisible,"keep window during save");
            Click(cancel.ExitBack);
        }
        await work;
        var added=Contents().Where(s=>s.EndsWith(".apfsdevice",StringComparison.Ordinal) && s!=At(names[0])).ToArray();
        Need(added.All(p=>DeviceWorkspaceReceipt.Load(p).Encode()==DeviceCode) &&
            added.Length+cancel.PendingNames.Length==12 && (added.Length==12 ||
            cancel.IsVisible && cancel.ExitNotice.Text.Contains("已停止")),"cancellation keeps precisely the committed prefix");
        if(cancel.ReviewingReceipts)Click(cancel.ExitWithout);
        else if(cancel.IsVisible)cancel.Close();
        Need(!cancel.IsVisible && NativeVolumeReceipt.Load(At("手动.apfsreceipt")).Disk==saved.NativeDisk,"manual file survived");
        Console.WriteLine("PASS  close review, device and disk files, partial save, stale review, cancellation, retry and no replacement");
    }
}

using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Use the actual receipt from an earlier completed private drive test.
    // Complete every dialog check without attaching a disk or starting Explorer.
    static async Task DiskDialogs(string folder,string expected)
    {
        const string prefix="fresh-apfs-";
        Need(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true) &&
            Root==Path.Combine(Environment.CurrentDirectory,"artifacts"),"dedicated scratch only");
        Need(folder.Length==prefix.Length+32 && folder.StartsWith(prefix,StringComparison.Ordinal) &&
            Guid.TryParseExact(folder[prefix.Length..],"N",out _) && expected.Length==64 &&
            expected.All(char.IsAsciiHexDigit),"private disk receipt arguments");
        string scratch=Path.Combine(Root,"scratch"),home=Path.Combine(scratch,folder),
            path=Path.Combine(home,"native.img"),file=Path.Combine(home,"disk-receipt.json");
        foreach(string current in new[]{Root,Screens,scratch,home,path,file})
            Need((File.GetAttributes(current)&FileAttributes.ReparsePoint)==0,"local fixture");
        Need(new FileInfo(file).Length is >0 and <65536,"bounded receipt");
        static string Sha(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
        var raw=File.ReadAllBytes(file);
        Need(expected.Equals(Sha(raw),StringComparison.OrdinalIgnoreCase),"known drive record");
        var saved=JsonSerializer.Deserialize<DriveStatus>(raw,new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Need(NativeVolumes.HasDiskPublication(saved) && saved.NativeXid>=2 && saved.NativeTargetName=="native.img" &&
            saved.Capacity is (4L<<20) or (16L<<20) &&
            saved.NativeDisk!.DiskBytes==new FileInfo(path).Length && saved.NativeHistoryKey==null &&
            saved.NativeDiskSha256==Sha(File.ReadAllBytes(path)),"checked disk for UI");
        string[] Entries()=>Directory.GetFileSystemEntries(home).Order(StringComparer.Ordinal).ToArray();
        var before=Entries();
        string run="disk-dialog-"+Guid.NewGuid().ToString("N"),reference=Path.Combine(scratch,run+".apfsreceipt");
        Directory.CreateDirectory(Path.Combine(Screens,run));
        Console.WriteLine("SCREENS  "+run);
        var manager=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]),letters:()=>['U'])
        {
            ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000,Width=875,Height=715
        };
        try
        {
            manager.Show();
            await Until(()=>manager.Actions.IsEnabled && manager.Cards.Items.Count==0,"idle manager");
            manager.ShowHome(true);
            manager.RememberPublication(saved);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            manager.UpdateLayout();
            var entry=manager.SelectedReceipt;
            Need(entry?.Disk==saved.NativeDisk && entry!.ImageBytes==saved.NativeDisk!.DiskBytes &&
                entry.Sha256==saved.NativeDiskSha256 && entry.PartitionSha256==saved.NativeSha256 &&
                manager.HomeSaved.IsVisible && manager.HomeExport.IsVisible &&
                !manager.SavedDigest.IsVisible && !manager.SavedKey.IsVisible,"whole-file export action");
            await CenterSnap(manager,Path.Combine(run,"saved-disk"));
            await manager.ExportVolumeReceipt(entry!,reference);
            Need(NativeVolumeReceipt.Load(reference).PartitionSha256==saved.NativeSha256 &&
                manager.HomeSavedHint.Text.Contains("已另存"),"export and compare both digests");
            manager.ShowHome(false);
            Need(manager.SavedDigest.Text==saved.NativeDiskSha256 && manager.SavedKey.Text=="" &&
                manager.ReceiptOwner.Text.Contains(".img"),"advanced field always refers to disk");
        }
        finally{manager.Close();}
        Need(!manager.IsVisible,"no second close prompt after manual export");
        await ExitReceiptChecks(saved,run);
        // Exercise the real file preflight twice. Reusing the published name must
        // refuse before mount. Accepting a new path must still leave it absent.
        string output=Path.Combine(home,run+".img");
        var fresh=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,(_,_)=>throw new IOException("flat only"))
        {
            ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
            Left=-32000,Top=-32000
        };
        fresh.Letters.SelectedItem=fresh.Letters.Items.Cast<string>().Last(s=>s[0] is >= 'T' and <= 'Z');
        async Task PickDisk()
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                fresh.DiskMode.IsChecked=true;
                fresh.SetDestination(path);
                fresh.Confirm.IsChecked=true;
                Need(fresh.Apply.IsEnabled,"preflight entry");
                Click(fresh.Apply);
                await Until(()=>fresh.Fields.IsEnabled,"refuse existing disk file");
                Need(!fresh.Apply.IsEnabled && fresh.Confirm.IsChecked==false && fresh.StatusLine.Text.Contains("目标镜像已经存在，不能覆盖") &&
                    !fresh.CreateDisk,"must refuse the existing disk file "+fresh.StatusLine.Text);
                fresh.SetDestination(output);
                Need(fresh.Confirm.IsEnabled && !fresh.Apply.IsEnabled && fresh.Confirm.IsChecked==false,
                    "fresh consent required "+fresh.StatusLine.Text);
                fresh.Confirm.IsChecked=true;
                Click(fresh.Apply);
                await Until(()=>!fresh.IsVisible || fresh.Fields.IsEnabled,"whole disk preflight",30000);
                Need(!fresh.IsVisible,"expected clean approval "+fresh.StatusLine.Text);
            }
            finally{if(fresh.IsVisible)fresh.Close();}
        }
        Task? pending=null;
        fresh.Loaded+=(_,_)=>pending=PickDisk();
        bool? accepted=fresh.ShowDialog();
        await (pending??throw new InvalidOperationException("dialog not loaded"));
        Need(accepted==true && fresh.CreateDisk && fresh.SizeMiB==16 && fresh.ResumePlan==null &&
            fresh.Destination==output && !File.Exists(output) && fresh.Letter is >= 'T' and <= 'Z',
            "new whole-disk choice, preflight without side effects");
        foreach(bool simple in new[]{true,false})
        {
            var dialog=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,
                (_,_)=>throw new InvalidOperationException("not a new blank"),simple:simple);
            try
            {
                dialog.ContinueFrom("",_=>null);
                dialog.Original.Text=path+".base.apfs";
                await dialog.LoadVolumeReceipt(reference);
                Need(!dialog.Apply.IsEnabled && dialog.StatusLine.Text.Contains("类型") &&
                    dialog.OriginalHash.Text=="","disk receipt cannot select a standalone volume");
                dialog.Original.Text=path;
                if(!simple)
                {
                    dialog.OriginalHash.Text=saved.NativeSha256!;
                    Click(dialog.Apply);
                    await Until(()=>dialog.PreviousFields.IsEnabled,"wrong digest");
                    Need(dialog.ResumePlan==null && dialog.StatusLine.Text.Length>0,"partition not disk");
                }
                await dialog.LoadVolumeReceipt(reference);
                Need(dialog.Apply.IsEnabled && dialog.OriginalHash.Text==saved.NativeDiskSha256 &&
                    (!simple || dialog.HashBox.Visibility==Visibility.Collapsed),"matching disk credential");
                Click(dialog.Apply);
                await Until(()=>dialog.PreviousFields.IsEnabled,"read both GPT headers and verify partition",60000);
                Need(dialog.DiskMode.Visibility==Visibility.Collapsed && !dialog.CreateDisk,"cannot change disk format when reopening");
                Need(dialog.ResumePlan?.Disk==saved.NativeDisk && dialog.ResumePlan?.Sha256==saved.NativeDiskSha256 &&
                    dialog.ResumePlan?.PartitionSha256==saved.NativeSha256 && !dialog.Apply.IsEnabled &&
                    dialog.KeepHistory.IsChecked!=true && !dialog.KeepHistory.IsEnabled &&
                    dialog.KeyPanel.Visibility!=Visibility.Visible && dialog.HistoryKey.Text=="" &&
                    dialog.DestinationHint.Text.Contains(".img"),"independent disk edit "+dialog.StatusLine.Text);
                dialog.SetDestination(path);
                Need(!dialog.Apply.IsEnabled && !dialog.Confirm.IsEnabled,"retain original disk");
                dialog.FullPath.Text=Path.Combine(home,run+".apfs");
                Need(!dialog.Apply.IsEnabled && !dialog.Confirm.IsEnabled,"no silent change of target format");
                dialog.SetDestination(Path.Combine(home,run+".img"));
                dialog.Confirm.IsChecked=true;
                Need(dialog.Apply.IsEnabled && !dialog.PreservingHistory && dialog.Destination.Length==0,
                    "choose only a new disk");
                var root=(FrameworkElement)dialog.Content;
                foreach(bool compact in new[]{false,true})
                {
                    var size=compact?new Size(412,302):new Size(596,684);
                    void Layout(){root.Measure(size);root.Arrange(new Rect(size));root.UpdateLayout();}
                    Layout();
                    if(compact)dialog.Viewport.ScrollToEnd();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Layout();
                    Need(dialog.Viewport.ScrollableWidth==0 && dialog.Viewport.ViewportHeight>50 &&
                        dialog.Apply.TranslatePoint(new(),root).Y+dialog.Apply.ActualHeight<=size.Height+1,
                        "disk dialog layout");
                    await CenterSnap(dialog,Path.Combine(run,(simple?"simple":"advanced")+(compact?"-short":"-disk")));
                }
                Click(dialog.Reselect);
                Need(dialog.ResumePlan==null && dialog.Confirm.IsChecked!=true && dialog.FullPath.Text.Length==0,
                    "reselect revokes consent");
            }
            finally{dialog.Close();}
        }
        Need(before.SequenceEqual(Entries()) && Sha(File.ReadAllBytes(path))==saved.NativeDiskSha256,
            "UI did not change any test disk or create an output");
        Console.WriteLine("PASS  disk receipt exported, reopened, wrong scope refused, path retained and consent reset");
    }
}

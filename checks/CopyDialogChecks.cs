using Apfs.Desktop;
using Apfs.Reader;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // No drive lookup, file picker or mount. The manager stays unloaded
    // and receives only injected letters and a synthetic status.
    static async Task CopyDialogChecks(string[] args)
    {
        bool disk=args[0]=="--disk-copy-dialog";
        Need(args.Length is 3 or 5 && args[1] is "en" or "zh" && Guid.TryParseExact(args[2],"N",out _) &&
            (args.Length==3?!disk:(disk?args[3] is "512" or "4096":Guid.TryParseExact(args[3],"N",out _)) &&
                args[4].Length==64 && args[4].All(Uri.IsHexDigit)),
            "bounded copy dialog arguments");
        bool en=args[1]=="en";
        string root=Path.Combine(Root,"scratch",(disk?"disk-request-":"existing-request-")+args[2]);
        foreach(string d in new[]{Root,Screens,Path.GetDirectoryName(root)!,root})
            Need((File.GetAttributes(d)&FileAttributes.ReparsePoint)==0,"ordinary test directory");
        string leaf=disk?(en?"exact-":"fold-")+args[3]+".img":(en?"sensitive":"folded")+"-source.apfs";
        string image=Path.Combine(root,leaf);
        string ext=disk?".img":".apfs";
        string target=Path.Combine(root,(en?"Family photos - edited":"旅行相册 - 副本")+ext);
        string apfs=en?"8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2":
            "2E4275103DA21CD40777C16679CE66D55ECC7D7EBCE3A3A5EDD873415860BB34";
        string hash=disk?args[4]:apfs;
        void Check()
        {
            Need((File.GetAttributes(image)&FileAttributes.ReparsePoint)==0 && new FileInfo(image).Length==(disk?6:4)<<20,
                "bounded input");
            var bytes=File.ReadAllBytes(image);
            Need(Convert.ToHexString(SHA256.HashData(bytes.AsSpan(disk?1<<20:0,4<<20)))==apfs &&
                Convert.ToHexString(SHA256.HashData(bytes))==hash && !File.Exists(target) &&
                !File.Exists(NativeVolumes.WorkspacePath(target)),"pinned original and no outputs");
        }
        Check();
        string? remembered=hash;
        var dialog=new CopyDriveDialog(null,['Q','T'],'T',[],_=>remembered,true);
        static void ShowHidden(CopyDriveDialog win)
        {
            win.ShowInTaskbar=false;win.ShowActivated=false;win.Opacity=0;
            win.WindowStartupLocation=WindowStartupLocation.Manual;win.Left=-32000;win.Top=-32000;
            win.Show();
        }
        async Task CheckLayout(CopyDriveDialog window,string label)
        {
            foreach(bool narrow in new[]{true,false})
            {
                window.Width=narrow?464:592;window.Height=narrow?398:666;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var view=(FrameworkElement)window.Content;
                Need(window.Viewport.ScrollableWidth==0 && window.Apply.IsVisible && window.Back.IsVisible &&
                    window.Letter.IsVisible && window.Apply.TranslatePoint(new(window.Apply.ActualWidth,
                        window.Apply.ActualHeight),view).Y<=view.ActualHeight &&
                    window.Letter.TranslatePoint(new(window.Letter.ActualWidth,0),view).X<
                        window.Back.TranslatePoint(new(0,0),view).X,"visible controls without overlap");
                if(narrow)continue;
                Need(window.Viewport.ScrollableHeight==0,"default size shows the complete safety note");
                var bitmap=new RenderTargetBitmap((int)view.ActualWidth,(int)view.ActualHeight,96,96,PixelFormats.Pbgra32);
                bitmap.Render(view);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                string file=$"copy-{label}{args[1]}-{Guid.NewGuid():N}.png";
                using var shot=new FileStream(Path.Combine(Screens,file),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                png.Save(shot);
                Console.WriteLine($"DIALOG  {file} scroll {window.Viewport.ScrollableHeight}");
            }
        }
        // Optionally exercise a live, multi-step scan. Only take the folder
        // token and original hash printed by existing-tail for this checkout.
        async Task LargeCheck()
        {
            string dir=Path.Combine(Root,"scratch","tail-"+args[3]);
            string original=Path.Combine(dir,"source.apfs"),destination=Path.Combine(dir,"Copy.apfs");
            const long size=(1020L<<20)+4096;
            void Verify()
            {
                Need((File.GetAttributes(dir)&FileAttributes.ReparsePoint)==0 &&
                    (File.GetAttributes(original)&(FileAttributes.SparseFile|FileAttributes.ReparsePoint))==
                    FileAttributes.SparseFile && new FileInfo(original).Length==size &&
                    !File.Exists(destination) && !File.Exists(NativeVolumes.WorkspacePath(destination)),
                    "bounded sparse control, no outputs");
                using var file=File.OpenRead(original);
                Need(Convert.ToHexString(SHA256.HashData(file))==args[4],"unchanged generated input");
            }
            Verify();
            foreach(bool stop in new[]{false,true})
            {
                var win=new CopyDriveDialog(original,['Q'],'Q',[],_=>args[4],true);
                try
                {
                    ShowHidden(win);
                    var points=new List<double>();
                    bool safe=true;
                    win.Busy.ValueChanged+=(_,e)=>
                    {
                        if(e.NewValue==0)return;
                        points.Add(e.NewValue);
                        safe&=!win.Busy.IsIndeterminate && !win.Apply.IsEnabled && !win.Choices.IsEnabled &&
                            win.Plan==null && win.StatusLine.Text.Contains(en?"Checking original":"正在核对原镜像") &&
                            win.StatusLine.Text.Contains($"{e.NewValue}%") &&
                            win.StatusLine.Text.Contains(DriveSpace.Format(size,true));
                        if(stop && points.Count==1)win.Close();
                    };
                    await win.CheckDestination(destination);
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    Need(safe && points.Count>0 && points[0]>0 && points[^1]<100 &&
                        points.SequenceEqual(points.Distinct().Order()) && !win.Busy.IsVisible,
                        "only monotone byte progress while blocked");
                    if(stop)
                        Need(points.Count==1 && !win.IsVisible && win.Plan==null && !win.Apply.IsEnabled,
                            "cancellation during scan discards queued reports");
                    else
                    {
                        Need(points.Count>30 && win.Plan?.UsesSparseStorage==true && win.Apply.IsEnabled &&
                            !win.StatusLine.IsVisible && win.Warning.Text.Contains(DriveSpace.Format(size,true)) &&
                            AutomationProperties.GetHelpText(win.Apply)==win.Warning.Text,"sparse copy disclosure");
                        await CheckLayout(win,"large-");
                        win.SetSource(null);
                        Need(win.Warning.Text==DriveText.CopyPrivacy && win.Plan==null,"discard transfer size");
                    }
                    Console.WriteLine($"SCAN  {points.Count} updates, last {points[^1]}%, cancelled {stop}");
                }
                finally{if(win.IsVisible)win.Close();}
            }
            Verify();
        }
        try
        {
            ShowHidden(dialog);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(!dialog.Apply.IsEnabled && !dialog.PickTarget.IsEnabled && dialog.Plan==null &&
                dialog.SelectedLetter=='T' && dialog.Title==(en?"Edit an APFS copy":"编辑 APFS 副本") &&
                dialog.Limits.Text==DriveText.CopyGuide && dialog.PickSource.ToolTip as string==DriveText.CopyLimits &&
                AutomationProperties.GetHelpText(dialog.PickSource).Contains("4096") &&
                AutomationProperties.GetHelpText(dialog.PickSource).Contains("512 MiB") &&
                AutomationProperties.GetHelpText(dialog.PickSource).Contains("64 GiB") &&
                AutomationProperties.GetHelpText(dialog.PickSource).Contains("NTFS"),"no default source");
            string longFolder=Path.Combine(root,new string('x',48),"🗂️ Family photos");
            dialog.SetSource(Path.Combine(longFolder,"selected.apfs"));
            Need(dialog.SourceFolder.Text.EndsWith("🗂️ Family photos") &&
                AutomationProperties.GetHelpText(dialog.SourceFolder)==longFolder,"keep the final folder visible");
            dialog.SetSource(image);
            Need(dialog.PickTarget.IsEnabled && !dialog.Apply.IsEnabled,"source alone is insufficient");
            var original=CopyDriveDialog.SourcePicker();
            var save=dialog.TargetPicker();
            Need(original.Filter.EndsWith("|*.apfs;*.img") && !original.DereferenceLinks && !original.AddToRecent,
                "allow both APFS image formats without following shortcuts");
            // WPF strips the leading dot when storing DefaultExt.
            Need(save.DefaultExt==ext[1..] && save.Filter.EndsWith("|*"+ext) && save.AddExtension &&
                save.FileName==Path.GetFileNameWithoutExtension(image)+DriveText.CopySuffix+ext &&
                !save.DereferenceLinks && !save.CreateTestFile && !save.AddToRecent,
                "file pickers preserve the input format and avoid test files");
            await dialog.CheckDestination(Path.ChangeExtension(target,disk?".apfs":".img"));
            Need(dialog.Plan==null && !dialog.Apply.IsEnabled && dialog.StatusLine.Text==DriveText.CopyExtension(ext),
                "a mismatched extension cannot open a copy");
            await dialog.CheckDestination(target);
            var plan=dialog.Plan??throw new IOException(dialog.StatusLine.Text);
            Need(dialog.Apply.IsEnabled && dialog.Ready.IsVisible && plan.SourceSha256==hash &&
                dialog.Needed.Text==DriveSpace.Format(plan.MinimumFreeBytes,true) &&
                dialog.Available.Text==DriveSpace.Format(plan.EditBytes) &&
                dialog.Reminder.Text.Contains(DriveText.DisconnectSave) &&
                AutomationProperties.GetHelpText(dialog.SourceName)==image &&
                AutomationProperties.GetHelpText(dialog.TargetName)==target &&
                AutomationProperties.GetHelpText(dialog.Apply).Contains(en?"deleted":"已删除"),
                "disclosures and separate local and APFS budgets");
            dialog.Letter.SelectedIndex=-1;
            Need(!dialog.Apply.IsEnabled && dialog.StatusLine.IsVisible,"explicit letter");
            dialog.Letter.SelectedIndex=0;
            Need(dialog.SelectedLetter=='Q' && dialog.Apply.IsEnabled && !dialog.StatusLine.IsVisible,"new choice");
            Need(plan.PartitionBytes==4<<20 && plan.ImageBytes==(disk?6:4)<<20 &&
                (disk?plan.SourcePartitionSha256==apfs && plan.SourceDisk?.SectorBytes.ToString()==args[3] &&
                    dialog.Warning.Text==DriveText.CopyDiskPrivacy:
                    plan.SourceDisk==null && plan.SourcePartitionSha256==null && dialog.Warning.Text==DriveText.CopyPrivacy),
                "whole disk check and shared volume warning");
            await CheckLayout(dialog,disk?"disk-":"");
            if(!disk && args.Length==5)await LargeCheck();
            await dialog.CheckDestination(image);
            Need(!dialog.Apply.IsEnabled && dialog.Plan==null && dialog.StatusLine.IsVisible &&
                !dialog.Ready.IsVisible,"bad destination clears prior plan");
            remembered=disk?apfs:new string('B',64);
            await dialog.CheckDestination(target);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(!dialog.Apply.IsEnabled && dialog.Plan==null && dialog.StatusLine.Text==DriveText.CopyChanged,
                "refuse a changed version from this window");
            remembered=null;
            await dialog.CheckDestination(target);
            Need(dialog.Apply.IsEnabled,"an original can be checked without a previous receipt");
            dialog.SetSource(null);
            Need(!dialog.Apply.IsEnabled && !dialog.PickTarget.IsEnabled && dialog.Plan==null &&
                !dialog.Folder.IsVisible && dialog.Warning.Text==DriveText.CopyPrivacy,
                "changing source clears both names and the disk warning");

            foreach(string mode in new[]{"busy","letter","runtime","cancel"})
            {
                var blocked=new CopyDriveDialog(image,['Q'],mode=="letter"?'T':'Q',
                    mode=="busy"?[plan.VolumeId]:[],_=>null,mode!="runtime");
                try
                {
                    ShowHidden(blocked);
                    var task=blocked.CheckDestination(target);
                    if(mode=="cancel")blocked.Close();
                    await task;
                    Need(!blocked.Apply.IsEnabled && mode switch
                    {
                        "busy"=>blocked.Plan==null && blocked.StatusLine.Text==DriveText.CopyBusy,
                        "letter"=>blocked.SelectedLetter==null && blocked.StatusLine.Text==DriveText.SelectLetter,
                        "runtime"=>blocked.StatusLine.Text==DriveText.WinFspMissing,
                        _=>blocked.Plan==null && !blocked.IsVisible
                    },"no stale opening on "+mode);
                }
                finally{if(blocked.IsVisible)blocked.Close();}
            }

            var sample=new DriveStatus
            {
                SessionId=Guid.NewGuid(),HostPid=123,StartedUtc=DateTimeOffset.UtcNow,Letter='Q',SourceKind="image",
                VolumeName=plan.VolumeName,VolumeId=plan.VolumeId,ContainerId=plan.ContainerId,VolumeSerialNumber=11,
                VolumeXid=plan.Checkpoint,Checkpoint=plan.Checkpoint,Capacity=plan.PartitionBytes,Partition=1,ReadOnly=false,
                SourceName=Path.GetFileName(image),WorkspaceName=Path.GetFileName(plan.Workspace),
                NativeExistingSha256=hash,NativeTargetName=Path.GetFileName(target),NativeCapacityBytes=plan.PartitionBytes,
                NativeXid=(int)plan.Checkpoint,NativeGeneration=0,NativeFreeBytes=plan.EditBytes,
                NativeContainerId=plan.ContainerId,NativeVolumeId=plan.VolumeId
            };
            if(plan.SourceDisk is {} layout)
            {
                // Use the wire shape consumed by the manager. The reader
                // keeps the original disk binding internal.
                var node=JsonSerializer.SerializeToNode(sample)!.AsObject();
                node["NativeExistingDisk"]=JsonSerializer.SerializeToNode(new{Layout=layout,PartitionSha256=apfs});
                sample=(node.Deserialize<DriveStatus>()!) with
                {
                    NativeDisk=new(layout.SectorBytes,plan.PartitionBytes,Guid.NewGuid(),Guid.NewGuid())
                };
            }
            foreach(bool home in new[]{true,false})
            {
                var card=new DriveCard(sample,home);
                Need(card.Mode==DriveText.CopyMode && card.Technical.Contains(DriveText.RetainedId) &&
                    card.StopLabel==DriveText.DisconnectSave && card.LocalState.Contains(Path.GetFileName(target)) &&
                    card.ShowSave==Visibility.Collapsed,"drive card distinguishes a retained volume");
            }
            // Construct the manager without showing it. Even an unexpected
            // request for a drive list must not leave the test process.
            var choice=new DriveChoice("Example",image,new DriveRequest{Images=[image]});
            var manager=new DriveCenter(choice,'T',list:_=>throw new InvalidOperationException("offline only"),
                letters:()=>['Q','T']);
            try
            {
                manager.ShowInventory([sample],[]);
                var advanced=manager.CopyDialog();
                try
                {
                    Need(advanced.PickTarget.IsEnabled && advanced.SelectedLetter=='T' &&
                        advanced.Letter.Items.Count==1 && advanced.SourceName.Text==Path.GetFileName(image),
                        "preselect the current file without offering an occupied letter");
                    await advanced.CheckDestination(target);
                    Need(!advanced.Apply.IsEnabled && advanced.StatusLine.Text==DriveText.CopyBusy,
                        "open volume withheld by the manager");
                }
                finally{advanced.Close();}
                manager.ShowHome(true);
                var simple=manager.CopyDialog();
                Need(!simple.PickTarget.IsEnabled && simple.SelectedLetter=='T',
                    "do not carry an advanced selection to Home");
                simple.Close();
                string saved=disk?new string('D',64):hash;
                var idle=sample with{WorkspaceGeneration=0,WorkspaceBytes=4096,WorkspaceFreeBytes=plan.PartitionBytes,
                    WorkspaceSha256=new string('A',64),NativeSha256=apfs,NativeDiskSha256=disk?saved:null};
                manager.RememberPublication(idle);
                Need(manager.SelectedReceipt==null && manager.SavedDigest.Text==saved,
                    "image digest is not a generated-volume receipt");
                manager.RememberImageLog(idle);
                Need(manager.HistoryRows.Items.Count==2 && manager.SelectedReceipt==null &&
                    manager.SelectedImageCheck?.WorkspaceSha256==idle.WorkspaceSha256 &&
                    manager.SavedDigest.Text==idle.WorkspaceSha256 && manager.HomeSaved.Visibility==Visibility.Visible,
                    "journal proof available separately");
                manager.HistoryRows.SelectedIndex=1;
                Need(manager.SelectedImageCheck==null && manager.SavedDigest.Text==saved &&
                    manager.HomeSaved.Visibility==Visibility.Collapsed,"switching proof type clears the export action");
            }
            finally
            {
                manager.HistoryRows.Items.Clear();
                manager.Close();
            }
        }
        finally{dialog.Close();}
        Check();
        Console.WriteLine("PASS  isolated "+(disk?"disk ":"")+"copy dialog "+args[1]);
    }
}

using Apfs.Desktop;
using Apfs.Reader;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task ImageDialogs(string[] args)
    {
        Need(args.Length==4 && Guid.TryParseExact(args[1],"N",out _) &&
            args.Skip(2).All(h=>h.Length==64 && h.All(char.IsAsciiHexDigit)),"bounded native image fixture identity");
        string root=Path.Combine(Root,"scratch","fresh-apfs-"+args[1]);
        foreach(var dir in new[]{Root,Path.GetDirectoryName(root)!,root})
            Need((File.GetAttributes(dir)&FileAttributes.ReparsePoint)==0,"ordinary test directory");
        string Hash(string path)
        {
            Need(Path.GetDirectoryName(path)==root &&
                (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0 && new FileInfo(path).Length<=16*1024*1024,
                "small local test file");
            using var f=File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(f));
        }
        string seed=Path.Combine(root,"seed.apfs"),log=Path.Combine(root,"first.apfswork");
        string target=Path.Combine(root,"dialog-"+Guid.NewGuid().ToString("N")+".apfs");
        string saved=Path.Combine(root,"saved-"+Guid.NewGuid().ToString("N")+".apfs");
        void Inputs()=>Need(Hash(seed)==args[2] && Hash(log)==args[3],"unchanged image and exact log bytes");
        Inputs();
        async Task ShowImage(Window window)
        {
            window.ShowInTaskbar=false;window.ShowActivated=false;window.Opacity=0;
            window.WindowStartupLocation=WindowStartupLocation.Manual;
            window.Left=-32000;window.Top=-32000;
            window.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
        void Fit(ImageDialog dialog)
        {
            Need(dialog.Apply.IsVisible && dialog.Back.IsVisible && dialog.Viewport.ScrollableWidth==0 &&
                dialog.Apply.TranslatePoint(new(dialog.Apply.ActualWidth,dialog.Apply.ActualHeight),
                    (FrameworkElement)dialog.Content).Y<=((FrameworkElement)dialog.Content).ActualHeight,
                "all actions reachable and no horizontal scroll");
        }
        var center=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>([]));
        try
        {
            await ShowImage(center);
            await Until(()=>center.Actions.IsEnabled,"new drive window");
            Need(center.BlankImage.IsVisible && !center.SaveImage.IsVisible,"new action and no workspace export");
            var blank=center.NewImageDialog(false);
            try
            {
                await ShowImage(blank);
                Need(!blank.Apply.IsEnabled && !blank.Identity.IsVisible && blank.NameField.IsVisible &&
                    blank.Capacity.Items.Count==NativeImages.SizesMiB.Count,"empty creation");
                blank.Capacity.SelectedIndex=0;
                blank.SetDestination(target);
                Need(blank.Destination.Text==Path.GetFileName(target) && blank.FullPath.Text==target && blank.FullPath.IsVisible,
                    "file name and full path separately visible");
                blank.FullPath.Text="relative.apfs";
                Need(!blank.Apply.IsEnabled && blank.StatusLine.IsVisible,"invalid edit disarms previous target");
                blank.FullPath.Text=target;
                Need(blank.Apply.IsEnabled && blank.Destination.Text==Path.GetFileName(target),"paste new target");
                blank.VolumeLabel.Text="bad:name";
                Need(!blank.Apply.IsEnabled && blank.StatusLine.IsVisible,"invalid volume label");
                blank.VolumeLabel.Text="摄影资料 · 测试";
                Need(blank.Apply.IsEnabled,"valid native label");
                await CenterSnap(blank,"image-create");Fit(blank);
                await blank.BeginWork();
                Need(blank.Result is {Files:0,Folders:0,Bytes:4194304} result && result.Sha256==Hash(target) &&
                    blank.Report.IsVisible && blank.Digest.Text==result.Sha256 && !blank.Fields.IsVisible,
                    "new image result "+blank.StatusLine.Text);
                await CenterSnap(blank,"image-created");Fit(blank);
                center.ChooseResult(blank.Result!);
                Need(center.LocalChanges.IsChecked==true && !center.SaveImage.IsVisible &&
                    !center.Connect.IsEnabled,"new blank selected and edit requires explicit new log");
            }
            finally{blank.Close();}

            var live=new DriveStatus
            {
                SessionId=Guid.NewGuid(),Letter='T',HostPid=123,StartedUtc=DateTimeOffset.UtcNow,
                SourceKind="image",SourceName=Path.GetFileName(seed),VolumeName="相机素材",
                ContainerId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),VolumeSerialNumber=5107,VolumeXid=1,
                Checkpoint=1,Partition=1,Capacity=4194304,ReadOnly=false,WorkspaceName=Path.GetFileName(log),
                WorkspaceBytes=new FileInfo(log).Length,WorkspaceGeneration=5
            };
            var card=new DriveCard(live);
            Need(card.ShowSave==Visibility.Visible && card.SaveId=="Save-"+live.SessionId.ToString("D") &&
                new DriveCard(live with {ReadOnly=true}).ShowSave==Visibility.Collapsed,"bound editable drive action");
            center.Cards.ItemsSource=new[]{card};
            center.Empty.Visibility=Visibility.Collapsed;
            center.ListTitle.Text="后台盘符  ·  1";
            await CenterSnap(center,"image-card");
            center.Scroll.ScrollToEnd();
            await CenterSnap(center,"image-card-footer");
            center.Scroll.ScrollToTop();
            var detach=center.NewSaveDialog(live);
            try
            {
                await ShowImage(detach);
                Need(!detach.Identity.IsVisible && detach.Expected.IsReadOnly &&
                    detach.Apply.Content is "卸载并另存" && !detach.Apply.IsEnabled,"live save is explicitly identified");
                detach.FullPath.Text=saved;
                Need(detach.Apply.IsEnabled,"enable preflight");
                await CenterSnap(detach,"image-detach");Fit(detach);
                // The target exists. It must be rejected before contacting any host.
                detach.FullPath.Text=target;
                await detach.BeginWork();
                Need(detach.Detached==null && detach.Result==null && detach.StatusLine.Text.Contains("已经存在"),
                    "preflight refusal before any handoff "+detach.StatusLine.Text);
                await CenterSnap(detach,"image-refused");Fit(detach);
            }
            finally{detach.Close();}
            await center.Reload();
            center.AddImage(seed);
            center.LocalChanges.IsChecked=true;
            center.SelectLog(log,false);
            await CenterSnap(center,"image-actions");
            Need(center.SaveImage.IsVisible && center.CheckLog.IsVisible,"choose native export");
            var save=center.NewImageDialog(true);
            try
            {
                await ShowImage(save);
                Need(save.Inputs.IsVisible && save.Identity.IsVisible && !save.NameField.IsVisible &&
                    save.Capacity.SelectedIndex==0,"save existing workspace");
                save.SetDestination(saved);
                save.Identity.IsExpanded=true;
                save.Expected.Text="1234";
                Need(!save.Apply.IsEnabled,"invalid previous digest");
                string wrong=(args[3][0]=='0'?"1":"0")+args[3][1..];
                save.Expected.Text=wrong;
                await save.BeginWork();
                Need(save.Result==null && !File.Exists(saved) && save.Apply.IsEnabled &&
                    save.StatusLine.Text.Contains("SHA-256"),"wrong log stopped before publish");
                await CenterSnap(save,"image-mismatch");Fit(save);
                save.Expected.Text=args[3];
                save.Capacity.SelectedItem=save.Capacity.Items.Cast<object>().Single(i=>i.ToString()=="16 MiB");
                await CenterSnap(save,"image-save");Fit(save);
                save.Width=save.MinWidth;save.Height=save.MinHeight;
                await CenterSnap(save,"image-small");Fit(save);
                await save.BeginWork();
                Need(save.Result is {Files:4,Folders:2,Bytes:16777216,Generation:>0} output &&
                    output.Sha256==Hash(saved) && output.WorkspaceSha256==args[3] &&
                    string.Equals(output.SourceSha256,args[2],StringComparison.OrdinalIgnoreCase),
                    "sealed export from a real WinFsp log "+save.StatusLine.Text);
                await CenterSnap(save,"image-saved");Fit(save);
                center.ChooseResult(save.Result!);
                Need(!center.SaveImage.IsVisible && center.LocalChanges.IsChecked==false,"clear prior edit when switching");
            }
            finally{save.Close();}
            Inputs();
            using var reader=Session.Image(saved);
            var catalog=reader.Read(reader.Inspect(reader.Layout.Single()).Selection.Volumes.Single());
            Need(reader.CheckSpace().Consistent && catalog.Root.Descendants().Count()==6 &&
                catalog.Root.Children.Any(e=>e.Name=="identity.txt"),"published copy opened with no workspace");
            Console.WriteLine("PASS  WPF create, wrong-log refusal, verified standalone APFS save and independent reopen");
        }
        finally{center.Close();}
    }
}

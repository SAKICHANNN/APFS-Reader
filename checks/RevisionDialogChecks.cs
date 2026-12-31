using Apfs.Desktop;
using Apfs.Reader;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Only the image dialog is constructed. Never start a drive host,
    // the device list, the desktop home window or a file picker.
    static async Task RevisionDialogChecks(string[] args)
    {
        Need(args.Length==5 && args[1] is "en" or "zh" && Guid.TryParseExact(args[2],"N",out _) &&
            args.Skip(3).All(s=>s.Length==64 && s.All(char.IsAsciiHexDigit)),"expected bounded test inputs");
        bool english=args[1]=="en";
        string root=Path.Combine(Root,"scratch","existing-"+args[2]);
        foreach(string d in new[]{Root,Path.GetDirectoryName(root)!,root})
            Need((File.GetAttributes(d)&FileAttributes.ReparsePoint)==0,"ordinary test directory");
        string prefix=Path.Combine(root,(english?"Unicode9":"Unicode9Folded")+"-replay");
        string image=prefix+".apfs",workspace=prefix+".apfswork",check=args[3].ToUpperInvariant();
        string output=Path.Combine(root,"dialog-"+Guid.NewGuid().ToString("N"));
        string proof=output+".apfscheck",target=output+".apfs";
        string Hash(string path)
        {
            Need(Path.GetDirectoryName(path)==root && (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0 &&
                new FileInfo(path).Length<=4<<20,"bounded ordinary sample");
            using var file=File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(file));
        }
        void Sources()=>Need(Hash(image)==(english?
            "8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2":
            "2E4275103DA21CD40777C16679CE66D55ECC7D7EBCE3A3A5EDD873415860BB34") &&
            Hash(workspace)==check,"unchanged pinned image and saved journal");
        Sources();
        var ended=new DriveStatus
        {
            SessionId=Guid.NewGuid(),HostPid=333,StartedUtc=DateTimeOffset.UtcNow,Letter='T',
            SourceKind="image",SourceName=Path.GetFileName(image),ContainerId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),
            VolumeName="Test",VolumeSerialNumber=11,VolumeXid=4,Partition=1,Checkpoint=4,Capacity=4L<<20,
            ReadOnly=false,WorkspaceName=Path.GetFileName(workspace),WorkspaceGeneration=2,
            WorkspaceBytes=new FileInfo(workspace).Length,WorkspaceSha256=check
        };
        ImageWorkspaceReceipt.Capture(ended).SaveNew(proof);

        var blank=new ImageDialog();
        var live=new ImageDialog(new ImageInputs(image,workspace,Live:ended));
        var bound=new ImageDialog(new ImageInputs(image,workspace,check));
        var save=new ImageDialog(new ImageInputs(image,workspace));
        try
        {
            Need(blank.PreserveVolume.Visibility==Visibility.Collapsed &&
                live.PreserveVolume.Visibility==Visibility.Collapsed &&
                blank.ReviewEdits.Visibility==Visibility.Collapsed && live.ReviewEdits.Visibility==Visibility.Collapsed,
                "ordinary closed images only");
            bound.PreserveVolume.IsChecked=true;
            bound.SetDestination(target);
            Need(bound.Expected.IsReadOnly && bound.Expected.Text==check && bound.Apply.IsEnabled &&
                bound.UseCheck.Visibility==Visibility.Collapsed && bound.ReviewEdits.Visibility==Visibility.Collapsed,
                "disconnect check reused without retyping");
            bound.Expected.Text=new string('A',64);
            Need(!bound.Apply.IsEnabled,"cannot substitute a different check");

            save.ShowInTaskbar=false;save.ShowActivated=false;save.Opacity=0;
            save.WindowStartupLocation=WindowStartupLocation.Manual;save.Left=-32000;save.Top=-32000;
            save.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(save.PreserveVolume.IsVisible && save.PreserveVolume.IsChecked==false &&
                save.SaveSpace.IsEnabled && save.Capacity.IsEnabled,"ordinary save is still the default");
            save.Capacity.SelectedIndex=1;
            save.SaveSpace.IsChecked=true;
            save.PreserveVolume.IsChecked=true;
            Need(!save.Capacity.IsVisible && !save.SaveSpace.IsVisible &&
                !save.Apply.IsEnabled && save.UseCheck.IsVisible && save.Expected.Text.Length==0 &&
                save.Safety.Text.Contains(english?"deleted":"已删除") &&
                AutomationProperties.GetHelpText(save.PreserveVolume).Contains("64 GiB") &&
                AutomationProperties.GetHelpText(save.PreserveVolume).Contains("NTFS") &&
                AutomationProperties.GetHelpText(save.PreserveVolume).Contains("512 MiB") &&
                AutomationProperties.GetHelpText(save.PreserveVolume).Contains("256 MiB") &&
                AutomationProperties.GetHelpText(save.PreserveVolume).Contains("1 GiB") &&
                AutomationProperties.GetHelpText(save.PreserveVolume).Contains("4 GiB") &&
                AutomationProperties.GetHelpText(save.PreserveVolume).Contains("16 GiB"),"accessible disclosure");
            save.PreserveVolume.IsChecked=false;
            Need(save.Capacity.SelectedIndex==1 && save.SaveSpace.IsChecked==true &&
                save.SaveSpace.IsEnabled && save.Capacity.IsEnabled,"ordinary options restored");
            save.PreserveVolume.IsChecked=true;
            await save.ReadRevisionCheck(proof);
            Need(save.Expected.Text==check && save.Expected.IsReadOnly,"imported check is pinned");
            foreach(bool narrow in new[]{true,false})
            {
                save.Width=narrow?490:604;
                save.Height=narrow?450:740;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var view=(FrameworkElement)save.Content;
                Need(save.Viewport.ScrollableWidth==0 && save.Apply.IsVisible && save.Back.IsVisible &&
                    save.Apply.TranslatePoint(new(save.Apply.ActualWidth,save.Apply.ActualHeight),view).Y<=view.ActualHeight,
                    "actions stay on screen at both sizes");
                if(narrow)continue;
                var frame=new RenderTargetBitmap((int)view.ActualWidth,(int)view.ActualHeight,96,96,PixelFormats.Pbgra32);
                frame.Render(view);
                var png=new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(frame));
                using var shot=new FileStream(output+".png",FileMode.CreateNew,FileAccess.Write,FileShare.None);
                png.Save(shot);
            }
            save.SetDestination(target);
            Need(save.Apply.IsEnabled,"ready with the retained check");
            string truncated=output+"-truncated.apfscheck";
            using(var broken=new FileStream(truncated,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                broken.Write(File.ReadAllBytes(proof).AsSpan(0,120));
            await save.ReadRevisionCheck(truncated);
            Need(!save.Apply.IsEnabled && !save.Expected.IsReadOnly && save.Expected.Text.Length==0,
                "a failed change cannot leave the old check armed");
            save.Expected.Text=new string('0',64);
            Need(!save.Apply.IsEnabled,"zero check refused");
            save.Expected.Text=new string('A',64);
            await save.BeginWork();
            Need(save.Result==null && save.StatusLine.Text.Length>0 && !File.Exists(target),"fail closed on wrong check");
            save.Expected.Clear();
            await save.PreviewRecovery();
            Need(!save.ReviewEdits.IsVisible && !save.ReviewCard.IsVisible && !save.Apply.IsEnabled,
                "a mismatched saved check cannot fall back to recovery");
            await save.ReadRevisionCheck(proof);
            await save.BeginWork();
            Need(save.Result?.Sha256==args[4].ToUpperInvariant() && Hash(target)==save.Result.Sha256 &&
                save.Result.WorkspaceSha256==check && save.Result.SourceSha256==Hash(image) &&
                save.Explanation.Text.Contains(english?"deleted":"已删除") && save.Report.IsVisible &&
                save.Summary.Text.Contains("4 MB") && !save.RecoverySaved,
                "checked output and disclosure "+save.StatusLine.Text);
            await RecoveryDialogChecks(image,workspace,output,proof,english);
            Sources();
            Console.WriteLine("PASS  offline revision dialog "+args[1]+" "+Path.GetFileName(output));
        }
        finally{save.Close();bound.Close();live.Close();blank.Close();}
    }
}

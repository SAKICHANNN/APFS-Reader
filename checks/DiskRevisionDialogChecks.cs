using Apfs.Desktop;
using Apfs.Reader;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Exercise only the closed image dialog with two small pinned APFS samples.
    static async Task DiskRevisionDialogChecks(string[] args)
    {
        Need(args.Length==6 && args[1] is "en" or "zh" && Guid.TryParseExact(args[2],"N",out _) &&
            args.Skip(3).All(x=>x.Length==64 && x.All(char.IsAsciiHexDigit)),"bounded GPT test inputs");
        bool english=args[1]=="en";
        string root=Path.Combine(Root,"scratch","existing-disk-"+args[2]);
        foreach(string d in new[]{Root,Path.GetDirectoryName(root)!,root})
            Need((File.GetAttributes(d)&FileAttributes.ReparsePoint)==0,"ordinary test directory");
        string prefix=Path.Combine(root,english?"exact-512":"fold-4096");
        string image=prefix+".img",workspace=prefix+".apfswork",original=args[3],check=args[4],planned=args[5];
        string output=Path.Combine(root,"disk-dialog-"+Guid.NewGuid().ToString("N"));
        string saved=output+".img",restored=output+"-review.img";
        const int pad=1<<20,size=4<<20,total=2*pad+size;
        byte[] Read(string path)
        {
            Need(Path.GetDirectoryName(path)==root && (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0 &&
                new FileInfo(path).Length is >0 and <=total,"ordinary bounded input");
            return File.ReadAllBytes(path);
        }
        static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        void Sources()
        {
            var data=Read(image);
            Need(data.Length==total && Hash(data)==original && Hash(Read(workspace))==check &&
                Hash(data.AsSpan(pad,size))==(english?
                    "8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2":
                    "2E4275103DA21CD40777C16679CE66D55ECC7D7EBCE3A3A5EDD873415860BB34"),
                "original disk, approved APFS fixture and closed journal");
        }
        string CheckResult(ImageDialog dialog,string path,bool review)
        {
            Need(dialog.Result?.Path==path && dialog.RecoverySaved==review && dialog.Report.IsVisible,
                "saved disk "+dialog.StatusLine.Text);
            var data=Read(path);
            var result=dialog.Result!;
            Need(data.Length==total && result.Bytes==total && result.Sha256==Hash(data) &&
                result.SourceSha256==original && result.WorkspaceSha256==check && result.Generation>0 &&
                result.Sha256!=original && result.Sha256!=planned && Hash(data.AsSpan(pad,size))==planned &&
                dialog.Digest.Text==result.Sha256 && dialog.Summary.Text.Contains("6 MB") &&
                dialog.Explanation.Text.Contains(english?"deleted":"已删除"),"whole disk report and private data warning");
            return result.Sha256;
        }
        Sources();
        var request=new DriveRequest {Images=[image]};
        ImageInputs? Choose(DriveRequest choice)=>ImageInputs.ClosedImage(choice,workspace,check);
        var selected=Choose(request);
        Need(selected is {Disk:true} && selected.Expected==check && Choose(request with {Partition=1})==selected &&
            Choose(request with {Images=[prefix+".IMG"]}) is {Disk:true} &&
            Choose(request with {Images=[prefix+".apfs"]}) is {Disk:false},"disk and flat image choices");
        foreach(var other in new[]{request with {Demo=true},request with {Snapshot=1},request with {Partition=2},
            request with {Images=[image,image]},request with {Images=["relative.img"]},request with {Images=[workspace]},
            request with {AllowPartial=true},request with {ResourceStreams=true},request with {LocalDrive=true},
            request with {Checkpoint=2,ExpectedVolumeXid=3}})
            Need(Choose(other)==null,"unsupported selection");
        ImageDialog Open(ImageInputs pair)=>new(pair)
        {
            ShowInTaskbar=false,ShowActivated=false,Opacity=0,
            WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000
        };
        var pair=selected! with {Expected=null};
        var bound=Open(selected!);
        var wrong=Open(pair);
        var recover=Open(pair);
        try
        {
            bound.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(bound.Title==SetupText.SaveDiskImage && !bound.Capacity.IsVisible && !bound.Capacity.IsEnabled &&
                !bound.SaveSpace.IsVisible && !bound.PreserveVolume.IsVisible && !bound.Identity.IsExpanded &&
                bound.Expected.IsReadOnly && !bound.ReviewEdits.IsVisible && !bound.UseCheck.IsVisible &&
                bound.Destination.Text.Contains(".img") && AutomationProperties.GetHelpText(bound.FullPath).Contains(".img") &&
                bound.Explanation.Text.Contains(".img") && !bound.Apply.IsEnabled,"whole disk mode only");
            bound.SetDestination(saved);
            Need(bound.Apply.IsEnabled,"retained check ready");
            bound.FullPath.Text=output+".apfs";
            await bound.BeginWork();
            Need(!bound.Apply.IsEnabled && bound.StatusLine.Text.Contains(".img") &&
                !File.Exists(output+".apfs") && !File.Exists(saved),"wrong extension clears destination");
            bound.FullPath.Text=image;
            Need(!bound.Apply.IsEnabled,"source cannot be the output");
            bound.SetDestination(saved);
            await CaptureReview(bound,output,"checked");
            await bound.BeginWork();
            string disk=CheckResult(bound,saved,false);
            bound.Hide();
            Sources();
            wrong.Expected.Text=new string('A',64);
            wrong.SetDestination(restored);
            await wrong.BeginWork();
            wrong.Expected.Clear();
            await wrong.PreviewRecovery();
            Need(wrong.Result==null && !wrong.Apply.IsEnabled && wrong.ReviewEdits.Visibility==Visibility.Collapsed &&
                wrong.ReviewCard.Visibility==Visibility.Collapsed && !File.Exists(restored),"no fallback on a wrong check");

            string[] Files()=>Directory.GetFileSystemEntries(root).Order().ToArray();
            var before=Files();
            recover.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(recover.UseCheck.IsVisible && recover.ReviewEdits.IsVisible && recover.ReviewHelp.IsVisible &&
                !recover.Apply.IsEnabled && !recover.Identity.IsExpanded,"missing check offers recovery");
            var pending=recover.PreviewRecovery();
            Need(!recover.Fields.IsEnabled && recover.Meter.IsVisible,"busy preview");
            recover.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pending;
            Need(!recover.ReviewCard.IsVisible && !recover.Apply.IsEnabled && recover.Fields.IsEnabled &&
                !recover.Meter.IsVisible && Files().SequenceEqual(before),"cancel disk review");
            await recover.PreviewRecovery();
            Need(recover.ReviewSpace.Text.Contains("134 MB") && recover.ReviewSpace.Text.Contains("6 MB") &&
                recover.ReviewCard.IsVisible && recover.ConfirmReview.IsVisible && !recover.Apply.IsEnabled &&
                Files().SequenceEqual(before),"whole disk preview and free space");
            recover.SetDestination(restored);
            await recover.BeginWork();
            Need(!File.Exists(restored) && !recover.Apply.IsEnabled,"consent required");
            recover.ConfirmReview.IsChecked=true;
            recover.SetDestination(saved);
            Need(recover.ConfirmReview.IsChecked==false && !recover.Apply.IsEnabled,"path change cancels consent");
            recover.ConfirmReview.IsChecked=true;
            await recover.BeginWork();
            Need(!recover.Apply.IsEnabled && recover.Result==null && !recover.ReviewCard.IsVisible &&
                Hash(Read(saved))==disk && Files().SequenceEqual(before),"collision keeps existing copy and forgets review");
            recover.SetDestination(restored);
            await recover.PreviewRecovery();
            recover.Width=490;recover.Height=450;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            recover.ConfirmReview.BringIntoView();
            await CaptureReview(recover,output,"narrow");
            recover.Width=604;recover.Height=740;
            recover.Viewport.ScrollToTop();
            await CaptureReview(recover,output,"review");
            recover.ConfirmReview.IsChecked=true;
            await recover.BeginWork();
            string recovered=CheckResult(recover,restored,true);
            Need(recovered!=disk && Hash(Read(saved))==disk &&
                recover.StatusLine.Text.Contains(english?"cannot be confirmed":"无法确认"),
                "separate disks with identical APFS data and visible freshness warning");
            await CaptureReview(recover,output,"recovered");
            Sources();
            Console.WriteLine($"PASS  offline disk revision dialog {args[1]} {Path.GetFileName(output)} {disk} {recovered}");
        }
        finally{recover.Close();wrong.Close();bound.Close();}
    }
}

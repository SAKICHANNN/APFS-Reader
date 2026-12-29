using Apfs.Desktop;
using Apfs.Mount;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task MediaFailureChecks()
    {
        foreach(uint code in new uint[]{0x8004B200,0x8004B201,0x8004B202,0x8004B205,0x8004B206,0x80004005})
        {
            bool retry=code is 0x8004B200 or 0x8004B201 or 0x8004B202 or 0x8004B205;
            var failure=new ShellThumbnail.ExtractionFailure(unchecked((int)code));
            var prompt=w.MediaProblem(@"R:\DCIM\Clip.mp4","Media sample  ·  卷版本 20",failure);
            await Dialog("未能提取缩略图");
            Need(failure.CanRetry==retry && Rendered<TextBox>(w.ModalContent).Any(x=>x.Text==$"0x{code:X8}") &&
                Rendered<TextBlock>(w.ModalContent).Any(x=>x.Text.Contains("无法判断文件是否损坏")) &&
                !Rendered<Image>(w.ModalContent).Any() && w.ModalButtons.Children.Count==(retry?2:1),
                "codec failure has code, no image, no implicit retry or integrity conclusion");
            if(code==0x8004B200)await Snap("thumbnail-unavailable");
            Action(retry?"再试一次":"关闭");
            Need((await prompt)==(retry?"again":"back") && !w.Veil.IsVisible,"choice requires explicit consent");
        }
        Console.WriteLine("PASS  six Windows thumbnail failures, user-initiated retry and blocked case");
    }

    // Optional. Requires the exact local media fixtures. Tests do not accept
    // arbitrary content or paths and never open the associated application.
    static async Task MediaWorkflow()
    {
        await ShellThumbnailChecks();
        await MediaFailureChecks();
        var files=new[]{"Photo.jpg","Clip.mp4"};
        string? letter=null;
        foreach(string name in new[]{"Blue","Orange","Blue"})
        {
            var image=Path.Combine(Root,"media-sample",name+".apfs");
            string sha=name=="Blue"?"49790bc1965dea8af6fcb2e74112ec1b08fd72ab7f81ed287ebb939859b0d57e":
                "4b4069cd07f42fee24093ebf3113d7f8b5da2ba93fe3842775f06dd0e8dccf57";
            var info=new FileInfo(image);
            Need(info is {Exists:true,Length:4194304} && !info.Attributes.HasFlag(FileAttributes.ReparsePoint),"ordinary synthetic image");
            await w.OpenImageAsync(image);await w.PendingListing;
            var s=w.Reader!;
            Need(s.Location==image && s.CheckImage().StoredSha256==sha && s.Catalog?.Stats.ReadableFiles==2,"exact pinned synthetic media");
            await w.Go(s.Catalog!.Find("DCIM")!);
            var grid=w.Listing;
            void Select(string file)
            {
                grid.SelectedItem=grid.Items.Cast<FileRow>().Single(row=>row.Name==file);
                grid.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            }
            void Invoke()=>w.ThumbnailMenu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Select(files[0]);
            Need(w.ThumbnailMenu.Visibility==Visibility.Visible && !w.ThumbnailMenu.IsEnabled,"no thumbnail extraction without the mount");
            Invoke();await w.PendingThumbnail;Need(!w.Veil.IsVisible,"ineligible invocation ignored");
            letter??=(string)w.LetterChoice.SelectedItem;
            Need(DriveLetters.Free(letter[0]) && w.LetterChoice.Items.Contains(letter),"reuse only the free test letter");
            w.LetterChoice.SelectedItem=letter;
            Click(w.AttachButton);
            await Until(()=>s.Mount is {Ready:true} && w.MountedPanel.IsVisible && !w.Veil.IsVisible,"media mount",30000);
            var group=s.Mount!;
            Need(group.Letter==letter[0],"test letter assigned");
            Select(files[0]);
            grid.SelectedItems.Add(grid.Items.Cast<FileRow>().Single(row=>row.Name==files[1]));
            grid.ContextMenu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            Need(!w.ThumbnailMenu.IsEnabled && w.ThumbnailMenu.Visibility==Visibility.Collapsed,"no automatic multi-selection decoding");
            grid.UnselectAll();
            Select(files[0]);
            Need(w.ThumbnailMenu.IsEnabled,"single file available");
            Invoke();await Dialog("从当前文件提取缩略图");
            Need(Rendered<TextBlock>(w.ModalContent).Any(t=>t.Text.Contains("缓存") && t.Text.Contains("保留")),"cache disclosure");
            Action("取消");await w.PendingThumbnail;
            Need(!w.Veil.IsVisible && group.Ready,"dismiss without extraction");
            Invoke();await Dialog("从当前文件提取缩略图");
            Select(files[1]);await w.PendingThumbnail.WaitAsync(TimeSpan.FromSeconds(5));
            Need(!w.Veil.IsVisible && group.Ready,"changing target retires prior confirmation");
            foreach(string file in files)
            {
                Select(file);
                Need(w.ThumbnailMenu.IsEnabled,"current file supports the intended action");
                var selected=grid.SelectedItem;
                Invoke();var one=w.PendingThumbnail;Invoke();
                Need(w.PendingThumbnail==one,"one active thumbnail request");
                await Dialog("从当前文件提取缩略图");
                if(file==files[0] && name=="Orange")await Snap("thumbnail-request");
                Action("提取这一张");
                await Until(()=>w.Veil.IsVisible && w.ModalTitle.Text is "本次提取的缩略图" or "操作没有完成" or "未能提取缩略图",
                    "fresh thumbnail result",30000);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if(w.ModalTitle.Text!="本次提取的缩略图")
                    throw new InvalidOperationException(string.Join(" | ",Rendered<TextBlock>(w.ModalContent).Select(t=>t.Text)
                        .Concat(Rendered<TextBox>(w.ModalContent).Select(t=>t.Text))));
                var picture=Rendered<Image>(w.ModalContent).Single(x=>AutomationProperties.GetAutomationId(x)=="CurrentMediaThumbnail");
                var frame=(BitmapSource)picture.Source;
                int width=frame.PixelWidth,height=frame.PixelHeight;
                Need(frame.IsFrozen && frame.Format==PixelFormats.Bgr32 && width>height && height>=48 &&
                    width<=2048 && s.Mount==group && group.Ready && selected==grid.SelectedItem,"frozen landscape frame while mounted");
                byte[] pixels=new byte[width*height*4];
                frame.CopyPixels(pixels,width*4,0);
                double[] mean=Enumerable.Range(0,3).Select(channel=>
                    Enumerable.Range(0,width*height).Average(i=>(double)pixels[i*4+2-channel])).ToArray();
                Console.WriteLine($"{name} {letter} {file} {width} x {height} mean RGB {string.Join(" ",mean.Select(x=>x.ToString("F1")))}");
                double[] expected=name=="Blue"?[24,102,200]:[235,119,21];
                Need(mean.Zip(expected).All(x=>Math.Abs(x.First-x.Second)<=16),"thumbnail corresponds to the current volume");
                await Snap("thumbnail-"+name.ToLowerInvariant()+(file==files[0]?"-photo":"-video"));
                if(name=="Orange" && file==files[1])
                    await Smallest("thumbnail",w.ModalButtons,w.DialogViewport,w.Dismiss);
                Action("关闭");await one;
                Need(!w.Veil.IsVisible && w.ModalContent.Children.Count==0 && group.Counters.Errors==0 &&
                    group.Counters.DeniedDataRequests==0 && !s.Failed,"release visual references and keep source readable");
            }
            s.Unmount();
            await Until(()=>s.Mount==null && w.MountPanel.IsVisible && DriveLetters.Free(letter[0]),"drive released",30000);
            Need(s.CheckImage().StoredSha256==sha,"mounted media image unchanged");
        }
        Console.WriteLine("PASS  repeated-letter Blue, Orange, Blue JPEG and MP4 previews, explicit confirmation, cancellation, bytes and cleanup");
    }
}

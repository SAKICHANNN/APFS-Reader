using Apfs.Desktop;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task CaptureReview(ImageDialog dialog,string output,string phase)
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var view=(FrameworkElement)dialog.Content;
        Need(dialog.Viewport.ScrollableWidth==0 && dialog.Back.IsVisible && dialog.Apply.IsVisible &&
            dialog.Apply.TranslatePoint(new(dialog.Apply.ActualWidth,dialog.Apply.ActualHeight),view).Y<=view.ActualHeight,
            "recovery actions fit at "+phase);
        var frame=new RenderTargetBitmap((int)view.ActualWidth,(int)view.ActualHeight,96,96,PixelFormats.Pbgra32);
        frame.Render(view);
        var png=new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(frame));
        using var shot=new FileStream(output+"-"+phase+".png",FileMode.CreateNew,FileAccess.Write,FileShare.None);
        png.Save(shot);
    }

    static async Task RecoveryDialogChecks(string image,string workspace,string output,string proof,bool english)
    {
        string target=output+"-review.apfs";
        string folder=Path.GetDirectoryName(output)!;
        string[] Files()=>Directory.GetFileSystemEntries(folder).Order().ToArray();
        string[] original=Files();
        var dialog=new ImageDialog(new ImageInputs(image,workspace))
        {
            ShowInTaskbar=false,ShowActivated=false,Opacity=0,
            WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000
        };
        Task Capture(string phase)=>CaptureReview(dialog,output,phase);
        try
        {
            dialog.Show();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(!dialog.ReviewEdits.IsVisible,"ordinary save has no recovery option");
            dialog.PreserveVolume.IsChecked=true;
            Need(dialog.ReviewEdits.IsVisible && dialog.ReviewHelp.IsVisible && !dialog.Apply.IsEnabled &&
                AutomationProperties.GetHelpText(dialog.ReviewEdits).Contains(english?"out of date":"最近"),
                "recovery offered only with a missing check");

            var pending=dialog.PreviewRecovery();
            Need(!dialog.Fields.IsEnabled && !dialog.Apply.IsEnabled && dialog.Meter.IsVisible,"busy preview");
            dialog.Back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await pending;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Need(!dialog.ReviewCard.IsVisible && dialog.Fields.IsEnabled && !dialog.Apply.IsEnabled &&
                !dialog.Meter.IsVisible && dialog.StatusLine.Text.Length>0,"canceled preview discarded");
            await dialog.PreviewRecovery();
            Need(dialog.ReviewCard.IsVisible && dialog.ConfirmReview.IsVisible && !dialog.Apply.IsEnabled &&
                !dialog.ReviewHelp.IsVisible && dialog.ReviewSpace.Text.Contains("132 MB") &&
                dialog.ReviewSpace.Text.Contains("4 MB") &&
                dialog.ReviewSummary.Text.Contains(english?"files":"文件") && dialog.Expected.Text.Length==0 &&
                dialog.FullPath.Text.Length==0 && Files().SequenceEqual(original),"read-only review without a destination");
            dialog.SetDestination(target);
            await dialog.BeginWork();
            Need(!dialog.Apply.IsEnabled && dialog.Result==null && Files().SequenceEqual(original),"consent required");
            dialog.ConfirmReview.IsChecked=true;
            Need(dialog.Apply.IsEnabled,"confirmation permits the reviewed copy");
            dialog.SetDestination(output+"-alternative.apfs");
            Need(dialog.ConfirmReview.IsChecked==false && !dialog.Apply.IsEnabled,"path change cancels consent");
            dialog.SetDestination(target);
            dialog.ConfirmReview.IsChecked=true;
            dialog.PreserveVolume.IsChecked=false;
            dialog.PreserveVolume.IsChecked=true;
            Need(!dialog.Apply.IsEnabled && !dialog.ReviewCard.IsVisible && dialog.ConfirmReview.IsChecked==false,
                "changing save mode forgets the plan");
            await dialog.PreviewRecovery();
            dialog.Expected.Text=new string('1',64);
            Need(!dialog.ReviewEdits.IsVisible && !dialog.ConfirmReview.IsVisible && !dialog.ReviewCard.IsVisible,
                "an entered check displaces recovery");
            dialog.Expected.Clear();
            Need(!dialog.Apply.IsEnabled && dialog.ReviewEdits.IsVisible,"clearing text cannot restore an approval");
            await dialog.PreviewRecovery();
            dialog.ConfirmReview.IsChecked=true;
            using(var held=new FileStream(workspace,FileMode.Open,FileAccess.Read,FileShare.None))
                await dialog.BeginWork();
            Need(!dialog.Apply.IsEnabled && dialog.Result==null && !dialog.ReviewCard.IsVisible &&
                dialog.ConfirmReview.IsChecked==false && Files().SequenceEqual(original),
                "contention discards the recovery plan with no new file");

            await dialog.PreviewRecovery();
            dialog.Width=490;dialog.Height=450;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            dialog.ConfirmReview.BringIntoView();
            await Capture("narrow");
            dialog.Width=604;dialog.Height=740;
            dialog.Viewport.ScrollToTop();
            await Capture("review");
            dialog.ConfirmReview.IsChecked=true;
            await dialog.BeginWork();
            Need(dialog.Result?.Path==target && dialog.RecoverySaved && dialog.Report.IsVisible &&
                dialog.Summary.Text.Contains("4 MB") &&
                dialog.StatusLine.Text.Contains(english?"cannot be confirmed":"无法确认") &&
                dialog.Explanation.Text.Contains(english?"deleted":"已删除") &&
                File.ReadAllBytes(output+".apfs").AsSpan().SequenceEqual(File.ReadAllBytes(target)),
                "unverified freshness stays visible after byte-for-byte readback");
            await Capture("recovered");
        }
        finally{dialog.Close();}

        var import=new ImageDialog(new ImageInputs(image,workspace));
        try
        {
            import.PreserveVolume.IsChecked=true;
            await import.PreviewRecovery();
            import.ConfirmReview.IsChecked=true;
            await import.ReadRevisionCheck(proof);
            Need(import.ReviewEdits.Visibility==Visibility.Collapsed && import.Expected.IsReadOnly &&
                import.ReviewCard.Visibility==Visibility.Collapsed && import.ConfirmReview.IsChecked==false,
                "a saved check takes precedence and invalidates recovery");
        }
        finally{import.Close();}
    }
}

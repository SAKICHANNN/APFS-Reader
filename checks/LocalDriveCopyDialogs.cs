using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task LocalDriveCopyDialogs(string root,string otherCheck)
    {
        string At(string name)=>Path.Combine(root,name);
        var created=LocalDrives.Create(At("Empty.apfswork"),"Empty");
        string file=created.Workspace,starter=created.Starter.Path,digest=created.InitialWorkspaceSha256;
        async Task Layout(ImageDialog w,string name,int width=570,int height=592)
        {
            var content=(FrameworkElement)w.Content;
            var size=new Size(width,height);
            void Arrange()
            {
                content.Measure(size);
                content.Arrange(new Rect(size));
                content.UpdateLayout();
            }
            Arrange();
            if(width<500)w.Viewport.ScrollToEnd();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Arrange();
            var at=w.Apply.TranslatePoint(new(),content);
            Need(!w.IsVisible && PresentationSource.FromVisual(content)==null &&
                w.Viewport.ScrollableWidth==0 && at.X>=0 && at.Y>=0 && at.X+w.Apply.ActualWidth<=width+1 &&
                at.Y+w.Apply.ActualHeight<=height+1,"copy view "+name);
            await CenterSnap(w,"local-copy-"+name);
        }
        foreach(string lang in new[]{"en","zh"})
        {
            UiLanguage.Start(["--lang",lang],CultureInfo.CurrentUICulture);
            var entry=new LocalDriveDialog(true,_=>null,file);
            var reviewInput=entry.CopySelection();
            Need(entry.ViewOnly.IsEnabled && !entry.EarlierVersions.IsEnabled &&
                entry.CopyImage.IsEnabled && reviewInput==new ImageInputs(starter,file,ClosedLocal:true) &&
                !entry.Apply.IsEnabled,"no check allows a separate inspection copy only");
            var review=new ImageDialog(reviewInput);
            try
            {
                string output=At(lang+"-review.apfs");
                review.SetDestination(At("Discard.apfs"));
                Need(!review.Apply.IsEnabled && review.ConfirmReview.Visibility==Visibility.Visible &&
                    review.Explanation.Text==LocalDriveText.ReviewInfo && review.Identity.Visibility==Visibility.Collapsed &&
                    review.SizeHint.Text.Contains("128 MB") && !review.SizeHint.Text.Contains("64 GiB"),
                    "explain missing evidence before saving");
                review.ConfirmReview.IsChecked=true;
                Need(review.Apply.IsEnabled,"explicit approval for a review copy");
                review.SetDestination(output);
                Need(!review.Apply.IsEnabled && review.ConfirmReview.IsChecked==false,"a new target needs a fresh choice");
                await review.BeginWork();
                Need(!File.Exists(output),"no implicit acceptance");
                review.ConfirmReview.IsChecked=true;
                await Layout(review,lang+"-before");
                await Layout(review,lang+"-compact",424,350);
                await review.BeginWork();
                Need(review.Result?.WorkspaceSha256==digest && review.Result.Path==output &&
                    review.StatusLine.Text==LocalDriveText.FreshnessUnknown && review.Heading.Text==LocalDriveText.ReviewSaved &&
                    review.Apply.Content.ToString()==LocalDriveText.ReadCopy && review.Detached==null &&
                    !File.Exists(At("Discard.apfs")),"review result retains its warning");
                await Layout(review,lang+"-saved");
            }
            finally{review.Close();}
            await entry.LoadCheck(otherCheck);
            var mismatched=entry.CopySelection();
            Need(mismatched is {Expected:not null,ClosedLocal:true} && mismatched.Expected!=digest,
                "copy binds the selected record");
            var refused=new ImageDialog(mismatched);
            try
            {
                string target=At(lang+"-refused.apfs");
                refused.SetDestination(target);
                Need(refused.Apply.IsEnabled && refused.Expected.IsReadOnly,"only the selected record is eligible");
                await refused.BeginWork();
                Need(refused.Result==null && !File.Exists(target) && refused.StatusLine.Text.Contains(lang=="en"?"doesn’t match":"不符") &&
                    refused.StatusLine.ToolTip!=null,
                    "a wrong check cannot silently become a review copy");
            }
            finally{refused.Close();}
            await entry.LoadCheck(At("missing.apfscheck"));
            Need(!entry.ViewOnly.IsEnabled && !entry.EarlierVersions.IsEnabled && !entry.CopyImage.IsEnabled && entry.CopySelection()==null,"failed record replacement disables fallback");
            entry.Close();
            var fresh=new LocalDriveDialog(true,p=>p==file?digest:null,file);
            var checkedSource=fresh.CopySelection();
            Need(fresh.ViewOnly.IsEnabled && fresh.EarlierVersions.IsEnabled && checkedSource?.Expected==digest && fresh.CopyImage.Content.ToString()==LocalDriveText.CopyChecked,
                "retain the known check");
            fresh.Close();
            var checkedCopy=new ImageDialog(checkedSource);
            try
            {
                string target=At(lang+"-matched.apfs");
                checkedCopy.SetDestination(target);
                Need(checkedCopy.Apply.IsEnabled && checkedCopy.ConfirmReview.Visibility==Visibility.Collapsed &&
                    checkedCopy.SaveSpace.Visibility==Visibility.Collapsed && checkedCopy.Capacity.Items.Count==1,
                    "no technical size or digest controls");
                await checkedCopy.BeginWork();
                Need(checkedCopy.Result?.WorkspaceSha256==digest && checkedCopy.Result.Path==target &&
                    checkedCopy.StatusLine.Text==LocalDriveText.CheckedSaved &&
                    checkedCopy.Apply.Content.ToString()==LocalDriveText.ReadCopy,"separate verified copy");
            }
            finally{checkedCopy.Close();}
            Need(Directory.EnumerateFiles(root,"*.apfscheck").Single()==otherCheck &&
                new FileInfo(file).Length==4096 && new FileInfo(starter).Length==4<<20,
                "neither path creates an opening record");
        }
        Console.WriteLine("PASS  bilingual standalone and inspection exports, choice reset, mismatched and missing checks");
    }
}

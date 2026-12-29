using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // This accepts only a receipt emitted by the dedicated two-session 4 MiB
    // exercise. Never open a user-selected file, start a host or set clipboard.
    static async Task ResumeDialogs(string folder,string digest)
    {
        const string prefix="fresh-apfs-";
        Need(folder.Length==prefix.Length+32 && folder.StartsWith(prefix,StringComparison.Ordinal) &&
            Guid.TryParseExact(folder[prefix.Length..],"N",out _) && digest.Length==64 && digest.All(char.IsAsciiHexDigit),
            "private resume receipt");
        string data=Path.Combine(Root,"scratch",folder);
        string source=Path.Combine(data,"first.apfs"),other=Path.Combine(data,"next.apfs");
        string target=Path.Combine(data,Guid.NewGuid().ToString("N")+".apfs");
        foreach(var path in new[]{Root,Screens,Path.Combine(Root,"scratch"),data,source,other})
            Need((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,"unredirected synthetic fixture");
        Need(new FileInfo(source).Length==4L<<20 && new FileInfo(other).Length==4L<<20,"expected two small publications");
        string[] Initial()=>Directory.GetFileSystemEntries(data).Order(StringComparer.Ordinal).ToArray();
        var before=Initial();
        string run="resume-"+Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(Screens,run));
        Console.WriteLine("SCREENS  "+run);
        string wrong=(char.ToUpperInvariant(digest[0])=='A'?"B":"A")+digest[1..];
        NewVolumeDialog Make(string initial)
        {
            var dialog=new NewVolumeDialog(null,NativeVolumes.CapacityBytes,(_,_)=>throw new InvalidOperationException("blank preflight"))
            {
                WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000,
                ShowActivated=false,ShowInTaskbar=false,Opacity=0
            };
            dialog.Letters.SelectedItem=dialog.Letters.Items.Cast<string>().First(x=>x[0] is >= 'T' and <= 'Z');
            dialog.ContinueFrom(initial,p=>p==source?digest:null);
            return dialog;
        }
        var d=Make("");
        var root=(FrameworkElement)d.Content;
        async Task Render(string name,bool compact=false,bool end=false)
        {
            var size=compact?new Size(412,302):new Size(596,684);
            void Layout(){root.Measure(size);root.Arrange(new Rect(size));root.UpdateLayout();}
            Layout();
            if(end)d.Viewport.ScrollToEnd();else d.Viewport.ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Layout();
            Need(!d.IsVisible && PresentationSource.FromVisual(root)==null &&
                d.Viewport.ScrollableWidth==0 && d.Viewport.ViewportHeight>60,"independent layout");
            bool first=d.ResumePlan==null;
            Control[] visible=first?[d.Original,d.ChoosePrevious,d.ChooseReceipt,d.OriginalHash,d.Back,d.Apply]:
                [d.Reselect,d.PreviousLocation,d.FullPath,d.ChoosePath,d.Letters,d.Confirm,d.Apply,d.Back];
            foreach(var c in visible)
            {
                var p=c.TranslatePoint(new(),root);
                Need(c.ActualWidth>32 && c.ActualHeight>10 && p.X>=-1 && p.X+c.ActualWidth<=size.Width+1 &&
                    c.Visibility==Visibility.Visible && c.Focusable && KeyboardNavigation.GetIsTabStop(c) &&
                    AutomationProperties.GetAutomationId(c).Length!=0,"keyboard navigation and width "+c.Name);
                if(c==d.Apply || c==d.Back)Need(p.Y>=0 && p.Y+c.ActualHeight<=size.Height+1,"fixed actions");
            }
            if(end)Need(d.Viewport.VerticalOffset>0 && d.Viewport.VerticalOffset>=d.Viewport.ScrollableHeight-1,"bottom");
            await CenterSnap(d,Path.Combine(run,name));
        }
        async Task Inspect()
        {
            Click(d.Apply);
            Need(!d.Apply.IsEnabled && !d.PreviousFields.IsEnabled,"no double check");
            await Until(()=>d.PreviousFields.IsEnabled,"check completed");
        }
        void CheckPlan(NewVolumeDialog form)
        {
            Need(form.ResumePlan is {MiB:4,Files:4,Folders:2,DataBytes:29140,RemainingBytes:491520,Xid:>=2} plan &&
                plan.Image==source && plan.Sha256==digest.ToUpperInvariant() && form.LabelInput.Text==plan.Label &&
                form.LabelInput.IsReadOnly && !form.Capacity.IsEnabled && form.Capacity.SelectedIndex==0 &&
                form.SizeHint.Text.Contains("480 KiB") && form.SpaceCalculation.Text.Contains("120 × 4096") &&
                form.PreviousLocation.Text==source &&
                form.PreviousFields.Visibility==Visibility.Collapsed && form.PreviousSummary.Visibility==Visibility.Visible &&
                form.Confirm.IsChecked==false && form.FullPath.Text=="" && !form.Apply.IsEnabled,
                "locked checked identity, remaining quota and mandatory separate destination "+form.StatusLine.Text);
        }
        try
        {
            Need(!d.Apply.IsEnabled && d.Fields.Visibility==Visibility.Collapsed,"no default destination");
            d.Original.Text="relative.apfs";
            d.OriginalHash.Text=digest;
            Need(!d.Apply.IsEnabled && d.StatusLine.Text!="","path syntax");
            d.Original.Text=source;
            Need(d.OriginalHash.Text==digest && d.HashHint.Text.Contains("本窗口") && d.Apply.IsEnabled,"same window digest");
            await Render("select");
            d.Original.Text=other;
            Need(d.OriginalHash.Text=="" && !d.Apply.IsEnabled,"digest belongs to one path");
            d.OriginalHash.Text=digest[..62]+"GG";
            Need(!d.Apply.IsEnabled,"non-hex digest");
            d.OriginalHash.Text=digest;
            await Inspect();
            Need(d.ResumePlan==null && d.StatusLine.Text.Contains("不符") && d.Fields.Visibility==Visibility.Collapsed,
                "wrong publication must fail before target selection "+d.StatusLine.Text);
            await Render("mismatch",true);
            d.Original.Text=source;
            Click(d.Apply);
            d.OriginalHash.Text=wrong;
            await Until(()=>d.PreviousFields.IsEnabled,"stale check");
            Need(d.ResumePlan==null && d.StatusLine.Text.Contains("变化"),"stale worker disarmed "+d.StatusLine.Text);
            d.OriginalHash.Text=" "+digest.ToLowerInvariant()+" ";
            await Inspect();
            CheckPlan(d);
            d.SetDestination(source.ToUpperInvariant());
            Need(!d.Confirm.IsEnabled && !d.Apply.IsEnabled && d.StatusLine.Text.Contains("新文件名"),"source overlap");
            await Render("overlap");
            d.SetDestination(target);
            d.Confirm.IsChecked=true;
            Need(d.Apply.IsEnabled,"separate destination");
            await Render("destination");
            await Render("compact",true,true);
            d.ApplyContrast(true);
            await Render("system",true);
            d.ApplyContrast(SystemParameters.HighContrast);
            Click(d.Reselect);
            Need(d.ResumePlan==null && d.FullPath.Text=="" && d.Confirm.IsChecked==false,"reselect revokes consent");
            await Inspect();
            CheckPlan(d);
            d.SetDestination(target);
            d.Confirm.IsChecked=true;
            d.Original.Text=other;
            Need(d.ResumePlan==null && !d.Apply.IsEnabled && d.Confirm.IsChecked==false && d.OriginalHash.Text=="",
                "stale hidden control revokes checked source and destination");
        }
        finally{d.Close();}

        var form=Make(source);
        async Task Modal()
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Click(form.Apply);
                await Until(()=>form.PreviousFields.IsEnabled,"modal identity check");
                CheckPlan(form);
                form.SetDestination(other);
                form.Confirm.IsChecked=true;
                Click(form.Apply);
                await Until(()=>form.Fields.IsEnabled,"preflight collision");
                Need(form.Confirm.IsChecked==false && !form.Apply.IsEnabled && form.StatusLine.Text.Contains("已经存在，不能覆盖"),
                    "refuse existing output "+form.StatusLine.Text);
                form.SetDestination(target);
                form.Confirm.IsChecked=true;
                Click(form.Apply);
                await Until(()=>!form.IsVisible || form.Fields.IsEnabled,"confirm new location");
                Need(!form.IsVisible,"confirmation refused "+form.StatusLine.Text);
            }
            finally{if(form.IsVisible)form.Close();}
        }
        Task? exercise=null;
        form.Loaded+=(_,_)=>exercise=Modal();
        bool? accepted=form.ShowDialog();
        await (exercise??throw new InvalidOperationException("dialog not loaded"));
        Need(accepted==true && form.Destination==target && form.SizeMiB==4 && form.ResumePlan?.Image==source &&
            form.Letter is >= 'T' and <= 'Z' && form.VolumeLabel==form.ResumePlan.Label,"locked preflight");
        var closing=Make(source);
        Click(closing.Apply);
        closing.Close();
        await Until(()=>!closing.CheckingPrevious,"source verification stopped on close");
        Need(closing.ResumePlan==null && closing.DialogResult!=true && Initial().SequenceEqual(before),
            "no new files or late acceptance");
        Console.WriteLine("PASS  resume digest, stale results, reselect, destination conflict, confirmation and close");
    }
}

using Apfs.Desktop;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Run before constructing MainWindow. The ordinary branch measures and
    // renders only the WPF content tree. It creates no top-level window,
    // invokes no file picker and never sends input to Windows.
    static async Task NewVolumeDialogs(bool modal=false)
    {
        int[] sizes=[4,16,64,128,192,512,1024,4096,16384,65536],pages=[136,644,2654,5333,8034,21537,43060,172287,690249,2763303];
        long Capacity(int mib)=>4096L*pages[Array.IndexOf(sizes,mib)];
        string target=Path.Combine(Root,"scratch","可写盘验收.apfs");
        string longTarget=Path.Combine(Root,"scratch",new string('集',93),new string('片',116)+".apfs");
        static char Choose(NewVolumeDialog d)
        {
            // A concurrent integration run may acquire the first letter (T) after rendering.
            // This dialog never mounts. Probe the opposite end and still enforce vacancy twice.
            var name=d.Letters.Items.Cast<string>().LastOrDefault(s=>s[0] is >= 'T' and <= 'Z')??
                throw new InvalidOperationException("No free synthetic test letter T-Z.");
            d.Letters.SelectedItem=name;
            return name[0];
        }
        if(modal)
        {
            await VolumeModal(Capacity,target,Choose);
            return;
        }

        string run="new-volume-"+Guid.NewGuid().ToString("N");
        foreach(string parent in new[]{Root,Screens})
            Need((File.GetAttributes(parent)&FileAttributes.ReparsePoint)==0,"local screen directory");
        Directory.CreateDirectory(Path.Combine(Screens,run));
        Console.WriteLine("SCREENS  "+run);
        int calls=0;
        string? seen=null;
        int size=0;
        var d=new NewVolumeDialog(null,Capacity,(path,mib)=>
        {
            Interlocked.Increment(ref calls);
            seen=path;size=mib;
            throw new IOException("工作区文件已存在。请更换镜像名称，已有文件不会被覆盖。");
        });
        var root=(FrameworkElement)d.Content;
        char drive=Choose(d);
        void Fit()
        {
            Need(PresentationSource.FromVisual(root)==null && !d.IsVisible,"detached content only");
            Need(d.Viewport.ScrollableWidth==0 && d.Viewport.ViewportHeight>60,"vertical scrolling only");
            if(d.StatusLine.Visibility==Visibility.Visible)
            {
                var notice=d.Notice.TranslatePoint(new(),root);
                Need(d.Notice.Visibility==Visibility.Visible && d.Notice.ActualHeight>=20 &&
                    notice.Y>=0 && notice.Y+d.Notice.ActualHeight<=d.Back.TranslatePoint(new(),root).Y &&
                    d.Notice.VerticalOffset==0 && d.Notice.ScrollableWidth==0,"message stays above actions");
            }
            foreach(var control in new Control[]{d.FullPath,d.LabelInput,d.ChoosePath,d.Capacity,d.Letters,
                d.BasePath,d.WorkspacePath,d.Confirm,d.Back,d.Apply})
            {
                var pos=control.TranslatePoint(new(),root);
                Need(control.ActualWidth>40 && control.ActualHeight>10 && pos.X>=-1 &&
                    pos.X+control.ActualWidth<=root.ActualWidth+1 && control.Visibility==Visibility.Visible &&
                    control.Focusable && KeyboardNavigation.GetIsTabStop(control) &&
                    !string.IsNullOrEmpty(AutomationProperties.GetAutomationId(control)),
                    "visible horizontal bounds, tab stop and UIA "+control.Name);
                if(control==d.Back || control==d.Apply)
                    Need(pos.Y>=0 && pos.Y+control.ActualHeight<=root.ActualHeight+1,"fixed action footer");
            }
            Need(d.Apply.IsDefault && !d.FullPath.AcceptsTab && !d.LabelInput.AcceptsTab,"default action and tab escape");
        }
        async Task Render(string name,bool small=false,bool bottom=false)
        {
            var viewport=small?new Size(412,302):new Size(596,642);
            void Layout()
            {
                root.Measure(viewport);
                root.Arrange(new Rect(viewport));
                root.UpdateLayout();
            }
            Layout();
            if(bottom)d.Viewport.ScrollToEnd();else d.Viewport.ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Layout();
            if(small)Need(d.Viewport.ScrollableHeight>0 && (bottom?d.Viewport.VerticalOffset>0:
                d.Viewport.VerticalOffset==0),"short form scroll position");
            Fit();
            if(bottom || name is "normal" or "four-gib" or "sixteen-gib" or "sixty-four-gib" or "whole-disk-64")
            {
                var check=d.Confirm.TranslatePoint(new(),d.Viewport);
                Need(check.Y>=0 && check.Y+d.Confirm.ActualHeight<=d.Viewport.ViewportHeight+1,
                    "consent stays fully reachable above the fixed footer");
            }
            if(name is "normal" or "four-gib" or "sixteen-gib" or "sixty-four-gib" or "whole-disk-64")
                foreach(var path in new[]{d.BasePath,d.WorkspacePath})
                    Need(path.ExtentHeight<=path.ViewportHeight+1 && path.ExtentWidth<=path.ViewportWidth+1 &&
                        path.ViewportHeight>0,"ordinary derived paths are visible without internal scrolling");
            await CenterSnap(d,Path.Combine(run,name));
        }
        void Arm()
        {
            Need(d.Confirm.IsEnabled && d.Confirm.IsChecked!=true && !d.Apply.IsEnabled,"fresh confirmation required");
            d.Confirm.IsChecked=true;
            Need(d.Apply.IsEnabled,"confirmed action available");
        }
        try
        {
            Need(!d.Confirm.IsEnabled && !d.Apply.IsEnabled && d.Capacity.Items.Count==sizes.Length &&
                d.Capacity.SelectedIndex==1,"default 16 MiB, no output armed");
            d.SetDestination(target);
            d.LabelInput.Text="摄影资料";
            Arm();
            await Render("normal");
            Need(d.Viewport.ScrollableHeight==0 && d.Notice.Visibility==Visibility.Collapsed,
                "ordinary path fits the normal content area");
            Need(d.DiskMode.Visibility==Visibility.Visible && d.DiskMode.IsChecked!=true &&
                d.DiskMode.Focusable && AutomationProperties.GetAutomationId(d.DiskMode)=="DiskImage",
                "advanced disk format is opt-in");
            d.DiskMode.IsChecked=true;
            Need(d.Confirm.IsChecked==false && !d.Confirm.IsEnabled && !d.Apply.IsEnabled &&
                d.FullPath.Text==target && d.Capacity.SelectedIndex==1,"format change never rewrites a path");
            string whole=Path.ChangeExtension(target,".img");
            d.SetDestination(whole);
            Arm();
            Need(d.SpaceCalculation.Text.Contains((int)Math.Ceiling(Apfs.Reader.NativeVolumes.MinimumDiskFreeBytes(16)/1048576d)+" MiB") &&
                d.DestinationHint.Text.Contains("2 MiB") && d.BasePath.Text==whole+".base.apfs" &&
                d.WorkspacePath.Text==whole+".apfswork","outer tables included in budget");
            await Render("whole-disk");
            d.DiskMode.IsChecked=false;
            Need(!d.Confirm.IsEnabled && !d.Apply.IsEnabled,"whole disk path rejected in flat mode");
            d.SetDestination(target);
            d.Capacity.SelectedIndex=sizes.Length-1;
            Arm();
            d.DiskMode.IsChecked=true;
            d.SetDestination(whole);
            Need(d.Capacity.SelectedItem?.ToString()=="64 GiB" &&
                d.Capacity.Items.Count==Apfs.Reader.NativeVolumes.DiskSizesMiB.Count &&
                d.SpaceCalculation.Text.Contains("77281 MiB") && d.SizeHint.Text.Contains("使用副本") &&
                d.SpaceCalculation.Text.Contains("底本和成品采用稀疏存储"),"retain the selected capacity and show the GPT budget");
            Arm();
            Need(!d.SpaceDetails.IsExpanded && d.SpaceDetails.Visibility==Visibility.Visible &&
                d.SizeHint.Text.Contains("10.54 GiB") && d.SizeHint.Text.Contains("75.47 GiB") &&
                !d.SizeHint.Text.Contains("4096") && !d.SizeHint.Text.Contains("MiB") &&
                AutomationProperties.GetHelpText(d.Capacity)==d.SizeHint.Text,"file and host limits before details");
            await Render("whole-disk-64");
            d.SpaceDetails.IsExpanded=true;
            await Render("whole-disk-detail",small:true,bottom:true);
            Need(d.Confirm.IsChecked==true && d.Apply.IsEnabled && calls==0 &&
                d.SpaceCalculation.ActualHeight>20,"revealing the calculation does not change consent or probe paths");
            d.SpaceDetails.IsExpanded=false;
            d.Capacity.SelectedIndex=Array.IndexOf(sizes,16384);
            Need(d.SpaceCalculation.Text.Contains("19461 MiB") && d.SizeHint.Text.Contains("使用副本"),
                "wide partition includes both outer regions");
            Arm();
            d.Capacity.SelectedIndex=Array.IndexOf(sizes,192);
            Need(d.SpaceCalculation.Text.Contains("成品采用稀疏存储") && !d.SpaceCalculation.Text.Contains("底本和成品"),
                "only the working disk is sparse at 192 MiB");
            Arm();
            d.Capacity.SelectedIndex=Array.IndexOf(sizes,4096);
            Need(d.Capacity.SelectedItem?.ToString()=="4 GiB" && d.SpaceCalculation.Text.Contains("4992 MiB") &&
                d.SpaceCalculation.Text.Contains("稀疏存储") && d.SpaceCalculation.Text.Contains("172287 × 4096"),
                "4 GiB partition, sparse starter and both outer regions");
            Arm();
            d.Capacity.SelectedIndex=1;
            Arm();
            await Render("whole-disk-short",small:true);
            d.DiskMode.IsChecked=false;
            d.SetDestination(target);
            Need(!d.Apply.IsEnabled && d.Capacity.Items.Count==sizes.Length && calls==0,"no probe on switch");
            for(int i=0;i<sizes.Length;i++)
            {
                d.Capacity.SelectedIndex=i;
                int seed=sizes[i] switch{65536=>128,16384=>64,4096=>32,_=>sizes[i]};
                Need(d.Capacity.SelectedItem?.ToString()==(sizes[i]<1024?sizes[i]+" MiB":(sizes[i]/1024)+" GiB") &&
                    d.SpaceCalculation.Text.Contains(pages[i]+" × 4096") && d.SpaceCalculation.Text.Contains("4 KiB") &&
                    d.SpaceCalculation.Text.Contains((sizes[i]+seed+146+(pages[i]+pages[i]/16+256)/256)+" MiB 可用空间") &&
                    d.SpaceCalculation.Text.Contains("稀疏存储")==(sizes[i]>=4096),
                    "file budget and local disk preflight");
                long limit=(pages[i]-1)*4096L;
                long host=Apfs.Reader.NativeVolumes.MinimumFreeBytes(sizes[i]);
                Need(d.SizeHint.Text.Contains(DriveSpace.Binary(limit)) &&
                    d.SizeHint.Text.Contains(DriveSpace.Binary(host,required:true)) &&
                    !d.SizeHint.Text.Contains("4096") && !d.SpaceDetails.IsExpanded,
                    "advertised file fits after its own filename and PC space rounds up");
                Arm();
                if(sizes[i]==4096)
                {
                    await Render("four-gib");
                    Need(d.SpaceCalculation.Text.Contains("4990 MiB") && d.SizeHint.Text.Contains("未压缩、未加密"),
                        "4 GiB advice and complete disk reservation");
                }
                if(sizes[i]==16384)
                {
                    await Render("sixteen-gib");
                    Need(d.SpaceCalculation.Text.Contains("19459 MiB") && d.SpaceCalculation.Text.Contains("底本和成品采用稀疏存储") &&
                        d.SizeHint.Text.Contains("未压缩、未加密") && d.SizeHint.Text.Contains("2.63 GiB") &&
                        d.SizeHint.ActualHeight<=3*d.SizeHint.FontSize*1.5,"16 GiB usable space, sparse image and full stage reservation");
                }
            }
            await Render("sixty-four-gib");
            Need(d.SpaceCalculation.Text.Contains("77279 MiB") && d.SpaceCalculation.Text.Contains("底本和成品采用稀疏存储") &&
                d.SizeHint.Text.Contains("未压缩、未加密") && d.SizeHint.Text.Contains("10.54 GiB") &&
                d.SizeHint.Text.Contains("使用副本"),"large capacity guidance and full stage reservation");
            d.Letters.SelectedIndex=-1;
            Need(!d.Apply.IsEnabled && d.Confirm.IsChecked==false && !d.Confirm.IsEnabled,"empty letter disarmed");
            d.Letters.SelectedItem=drive+":";
            Arm();
            d.LabelInput.Text="新的卷名";
            Arm();
            foreach(string invalid in new[]{"bad:name"," trailing ","a\\b","a\u202eb",new string('名',86)})
            {
                d.LabelInput.Text=invalid;
                Need(!d.Confirm.IsEnabled && !d.Apply.IsEnabled && d.StatusLine.Visibility==Visibility.Visible,
                    "invalid volume label");
            }
            d.LabelInput.Text=new string('名',85);
            Arm();
            d.LabelInput.Text="样本卷";
            Arm();
            foreach(string invalid in new[]{"relative.apfs",target+"work",Path.Combine(Root,new string('x',244)+".apfs")})
            {
                d.FullPath.Text=invalid;
                Need(!d.Apply.IsEnabled && d.Confirm.IsChecked==false && d.StatusLine.Visibility==Visibility.Visible &&
                    !d.BasePath.Text.Contains(target),"invalid derived name disarmed");
            }
            Need(d.StatusLine.Text.Contains("缩短") && d.StatusLine.Text.Contains(".base.apfs"),
                "explain the extra space needed for the derived name");
            await Render("path-error");
            await Render("compact-error",small:true);
            d.SetDestination(longTarget);
            Arm();
            Need(d.BasePath.Text==longTarget+".base.apfs" && d.WorkspacePath.Text==longTarget+".apfswork" &&
                d.BasePath.IsReadOnly && d.WorkspacePath.IsReadOnly,"both full derived names");
            await Render("compact-long",small:true);
            await Render("compact-confirm",small:true,bottom:true);
            d.ApplyContrast(true);
            Need(Equals(d.Resources["Sheet"],SystemColors.WindowBrush) &&
                Equals(d.Resources["Muted"],SystemColors.WindowTextBrush) &&
                d.Letters.ItemContainerStyle?.TargetType==typeof(ComboBoxItem) &&
                ContrastRatio((Brush)d.Resources["Ink"],(Brush)d.Resources["Sheet"])>=4.5,
                "local high-contrast branch and system colour pair");
            await Render("system-colours");
            await Render("system-compact",small:true,bottom:true);
            d.ApplyContrast(SystemParameters.HighContrast);
            Need(calls==0 && d.Confirm.IsChecked==true,"editing and palette changes never preflight");
            Click(d.Apply);
            await Until(()=>d.Fields.IsEnabled && d.StatusLine.Visibility==Visibility.Visible,"preflight result");
            Need(d.StatusLine.Text.Contains("已存在"),$"wrong refusal on {drive} after {calls} probes: {d.StatusLine.Text}");
            Need(calls==1 && seen==longTarget && size==sizes[^1] && d.Confirm.IsChecked==false &&
                !d.Apply.IsEnabled && d.Destination=="" && d.DialogResult!=true,"reject without result");
            await Render("refused",bottom:true);
            Arm();
        }
        finally{d.Close();}
        await SimpleVolumeDialog(run,sizes,pages,Capacity);
        await VolumeClosePending(Capacity,target,Choose);
        Console.WriteLine("PASS  detached writable-volume fields, tab stops, consent, system colours and late completion");
    }

    // Observe completion of the actual async-void click handler, not just
    // return from the injected worker, which precedes the UI continuation.
    sealed class ClickCompletion(SynchronizationContext caller):SynchronizationContext
    {
        readonly TaskCompletionSource done=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Returned=>done.Task;
        public override void Post(SendOrPostCallback d,object? state)=>caller.Post(d,state);
        public override void OperationCompleted()=>done.TrySetResult();
    }

    sealed class DetachedKeys(Visual visual):PresentationSource
    {
        public override Visual RootVisual {get;set;}=visual;
        public override bool IsDisposed=>false;
        protected override CompositionTarget GetCompositionTargetCore()=>null!;
    }

    static async Task VolumeClosePending(Func<int,long> capacity,string target,Func<NewVolumeDialog,char> choose)
    {
        using var release=new ManualResetEventSlim();
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var d=new NewVolumeDialog(null,capacity,(_,_)=>
        {
            started.TrySetResult();
            if(!release.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException();
        });
        bool closed=false;
        d.Closed+=(_,_)=>closed=true;
        try
        {
            choose(d);d.SetDestination(target);d.Confirm.IsChecked=true;
            var context=SynchronizationContext.Current??throw new InvalidOperationException("No UI context");
            var click=new ClickCompletion(context);
            try
            {
                SynchronizationContext.SetSynchronizationContext(click);
                Click(d.Apply);
            }
            finally{SynchronizationContext.SetSynchronizationContext(context);}
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Need(!d.Fields.IsEnabled && !d.Apply.IsEnabled && d.Back.IsEnabled,"pending request locked, cancel enabled");
            var esc=new KeyEventArgs(Keyboard.PrimaryDevice,new DetachedKeys(d),Environment.TickCount,Key.Escape)
                {RoutedEvent=Keyboard.PreviewKeyDownEvent};
            d.RaiseEvent(esc);
            Need(esc.Handled && closed && !click.Returned.IsCompleted,"Escape closes before worker returns");
            release.Set();
            await click.Returned.WaitAsync(TimeSpan.FromSeconds(5));
            Need(d.DialogResult!=true && d.Destination=="" && d.VolumeLabel=="" && d.SizeMiB==0 &&
                d.Letter=='\0',"no result from a closed dialog");
        }
        finally{release.Set();if(!closed)d.Close();}
    }

    // A separate explicit mode for the isolated modal runner. WPF permits
    // DialogResult=true only on ShowDialog(), never on a modeless window.
    static async Task VolumeModal(Func<int,long> capacity,string target,Func<NewVolumeDialog,char> choose)
    {
        int calls=0;
        var d=new NewVolumeDialog(null,capacity,(path,mib)=>
        {
            if(path!=target || mib!=16)throw new InvalidOperationException("Unexpected request");
            if(Interlocked.Increment(ref calls)==1)throw new IOException("模拟位置冲突");
        })
        {
            WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000,
            ShowActivated=false,ShowInTaskbar=false,Opacity=0
        };
        char drive=choose(d);
        async Task Exercise()
        {
            try
            {
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                d.SetDestination(target);d.LabelInput.Text="重试通过";d.Confirm.IsChecked=true;
                Click(d.Apply);
                await Until(()=>d.Fields.IsEnabled && d.StatusLine.Text.Contains("模拟位置冲突"),"retry notice");
                Need(!d.Apply.IsEnabled && d.Confirm.IsChecked==false && calls==1,"retry needs explicit consent");
                d.Confirm.IsChecked=true;
                Click(d.Apply);
                await Until(()=>!d.IsVisible,"modal completion");
            }
            finally{if(d.IsVisible)d.Close();}
        }
        Task? exercise=null;
        d.Loaded+=(_,_)=>exercise=Exercise();
        bool? accepted=d.ShowDialog();
        await (exercise??throw new InvalidOperationException("Dialog not loaded"));
        Need(accepted==true && calls==2 && d.Letter==drive && d.Destination==target && d.VolumeLabel=="重试通过" &&
            d.SizeMiB==16 && !d.CreateDisk,"exact confirmed parameters");
        Console.WriteLine("PASS  modal synthetic refusal, reconfirmation and acceptance");
    }
}

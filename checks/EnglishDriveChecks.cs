using System.Globalization;
using System.Windows;
using System.Windows.Input;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    static async Task OpeningChecks(DriveCenter win,DriveStatus status)
    {
        bool en=UiLanguage.English;
        var ready=new TaskCompletionSource<DriveStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedList=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<string>? feed=null;
        DriveStatus? reply=null;
        var opening=win.WatchNativeOpening('T',false,false,(_,updates)=>
        {
            feed=updates;
            return ready.Task;
        },(s,_)=>
        {
            reply=s;
            return checkedList.Task;
        });
        Need(feed!=null && win.Notice.Text==DriveText.CreatingDrive('T') && win.Busy.IsIndeterminate &&
            !win.Actions.IsEnabled && win.Cancel.IsEnabled && win.Cancel.IsVisible,"new drive is pending");
        feed!.Report("正在回读新镜像并核对 SHA-256  ·  47%");
        await Until(()=>win.Busy.Value==47 && !win.Busy.IsIndeterminate,"actual active pass");
        Need(win.Notice.Text==(en?"T:  ·  Reading back the new copy  ·  47%":"T:  ·  正在回读新副本  ·  47%") &&
            System.Windows.Automation.AutomationProperties.GetLabeledBy(win.Busy)==win.Notice,
            "current phase is localized and labels the progress bar");
        await Until(()=>win.Elapsed.IsVisible,"elapsed time is separate from the phase");
        await CenterSnap(win,en?"home-en-opening":"home-zh-opening");
        feed.Report("private example  ·  99%");
        await Until(()=>win.Busy.IsIndeterminate && win.Busy.Value==0,"unknown report is not progress");
        Need(!win.Notice.Text.Contains("private") && !win.Notice.Text.Contains('%'),"no unrecognized text at home");
        feed.Report("正在比对新镜像与来源  ·  100%");
        await Until(()=>win.Notice.Text.Contains(en?"Comparing":"比对") && win.Notice.Text.Contains("100%"),"last phase");
        Need(win.Busy.IsIndeterminate && !opening.IsCompleted && reply==null &&
            !win.Actions.IsEnabled,"100 percent cannot connect a drive");
        ready.SetResult(status);
        await Until(()=>reply==status,"worker returned, pending refresh");
        feed.Report("正在写入空白底本  ·  21%");
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Need(win.Notice.Text==DriveText.ConfirmingDrive('T') && !win.Actions.IsEnabled &&
            win.Busy.IsIndeterminate,"no progress after the worker's reply");
        checkedList.SetResult();
        await opening;
        Need(win.Actions.IsEnabled && !win.Busy.IsVisible && !win.Cancel.IsVisible,"returned control");

        reply=null;
        var refused=new TaskCompletionSource<DriveStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed=win.WatchNativeOpening('T',true,false,(_,p)=>{feed=p;return refused.Task;},
            (s,_)=>{reply=s;return Task.CompletedTask;});
        Need(win.Notice.Text==DriveText.CreatingVersion('T'),"version-specific message");
        feed.Report("正在核对来源镜像  ·  11%");
        await Until(()=>win.Busy.Value==11,"source pass");
        refused.SetException(new System.IO.IOException("Test opening refused"));
        await failed;
        feed.Report("正在核对来源镜像  ·  99%");
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Need(reply==null && win.Notice.Text.Contains("Test opening refused") &&
            win.Busy.IsIndeterminate && win.Busy.Value==0 && win.Actions.IsEnabled,"refusal clears the percentage");

        var canceled=new TaskCompletionSource<DriveStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken current=default;
        var stopping=win.WatchNativeOpening('T',false,false,(token,p)=>
        {
            current=token;
            feed=p;
            return canceled.Task;
        },(s,_)=>{reply=s;return Task.CompletedTask;});
        feed.Report("正在写入独立的新镜像  ·  64%");
        await Until(()=>win.Busy.Value==64,"write pass");
        win.Cancel.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
        feed.Report("正在写入独立的新镜像  ·  96%");
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Need(current.IsCancellationRequested && !win.Cancel.IsEnabled && win.Busy.IsIndeterminate &&
            win.Notice.Text==DriveText.Stopping,"cancel cannot be hidden by a queued update");
        canceled.SetCanceled(current);
        await stopping;
        Need(reply==null && win.Actions.IsEnabled && win.Notice.Text==DriveText.NativeCanceled,
            "keep files after cancellation");
    }

    static async Task DeviceCloseWait(DriveCenter win)
    {
        var prior=win.Notice.Text;
        bool en=UiLanguage.English,completed=false;
        var worker=new TaskCompletionSource<DriveStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<NativeSaveStep>? progress=null;
        var pending=win.WatchDisconnect('T',p=>{progress=p;return worker.Task;},s=>
        {
            completed=true;
            return Task.CompletedTask;
        });
        progress!.Report(NativeSaveStep.WaitingForDeviceEdits);
        await Until(()=>win.Notice.Text.Contains(en?"verify local changes":"核对本地改动"),"waiting for device release");
        Need(win.Notice.Text.Contains("T:") && win.Notice.Text.Contains(en?"Keep the disk connected":"保持硬盘连接") &&
            !pending.IsCompleted && !completed && win.Busy.IsIndeterminate &&
            !win.Actions.IsEnabled && !win.Cancel.IsVisible,"still waiting, no success or cancellation");
        await CenterSnap(win,en?"home-en-device-wait":"home-zh-device-wait");
        worker.SetException(new System.IO.IOException("Device still busy"));
        await pending;
        progress.Report(NativeSaveStep.WaitingForDeviceEdits);
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Need(!completed && win.Notice.Text.Contains("Device still busy") && win.Actions.IsEnabled,
            "a refused drain wins over any late waiting notice");
        win.Notice.Text=prior;
    }

    static async Task EnglishHome()
    {
        var zh=CultureInfo.GetCultureInfo("zh-CN");
        var en=CultureInfo.GetCultureInfo("en-US");
        var culture=CultureInfo.CurrentCulture;
        Need(UiLanguage.Start([],zh).Length==0 && !UiLanguage.English && DriveText.FindDisks=="查找硬盘","Chinese default");
        Need(DriveText.SavingImage('T',NativeSaveStep.CheckingFiles).Contains("保存改动") &&
            DriveText.SavingImage('T',NativeSaveStep.VerifyingImage).Contains("保持硬盘连接"),"Chinese save steps");
        var phases=Enum.GetValues<NativePreparationStep>();
        var chinese=phases.Select(step=>DriveText.OpeningPass('T',step,37)).ToArray();
        Need(chinese.Distinct().Count()==phases.Length && chinese.All(s=>s.Contains("正在") &&
            s.Contains("T:") && s.EndsWith("37%")),"distinct Chinese preparation passes");
        Need(UiLanguage.Start(["--drives"],en) is ["--drives"] && UiLanguage.English,"English default");
        Need(UiLanguage.Start(["--lang","zh","--image","照片.img"],en) is ["--image","照片.img"] &&
            !UiLanguage.English,"explicit language preserves filenames");
        Need(UiLanguage.Start(["--lang","bad","--browse"],en) is ["--lang","bad","--browse"],"unknown language rejected");
        Need(UiLanguage.Start(["--lang","en"],zh).Length==0 && UiLanguage.English &&
            CultureInfo.CurrentCulture==culture,"English interface, unchanged culture");

        var english=phases.Select(step=>DriveText.OpeningPass('T',step,37)).ToArray();
        Need(english.Distinct().Count()==phases.Length && english.All(s=>s.All(c=>c<256) &&
            s.Contains("T:") && s.EndsWith("37%")),"distinct English preparation passes");

        const string label="我的相册";
        var disk=new Target(8,1,"Archive · "+label,"USB",512,16L<<30,1<<20,4L<<30,Guid.NewGuid(),Guid.NewGuid());
        typeof(Target).GetProperty("HardwareToken",System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic)!.SetValue(disk,new string('C',64));
        var status=new DriveStatus
        {
            SessionId=Guid.NewGuid(),Letter='T',HostPid=500,StartedUtc=DateTimeOffset.UtcNow,
            SourceKind="device",SourceName=disk.ToString(),VolumeName=label,ContainerId=Guid.NewGuid(),
            VolumeId=Guid.NewGuid(),VolumeSerialNumber=501,VolumeXid=20,Checkpoint=20,Partition=1,Capacity=disk.Size
        };
        var offer=new ReadOnlyVolume(1,status.ContainerId,20,disk.Size,status.VolumeId,20,label,12000,9,VolumeRestriction.None);
        var rows=HomeVolume.Describe([offer,offer with{Volume=Guid.NewGuid(),Restriction=VolumeRestriction.Encrypted},
            offer with{Volume=Guid.NewGuid(),Restriction=VolumeRestriction.Sealed},
            offer with{Volume=Guid.NewGuid(),Restriction=(VolumeRestriction)99}]);
        Need(rows.All(r=>r.Title==label && r.Summary.Contains("Same name")) && rows[0].Available &&
            rows[0].Summary.Contains(12000.ToString("N0")) && rows[1].Summary.Contains("encrypted") &&
            rows[2].Summary.Contains("protected") && rows[3].Summary.Contains("not supported") &&
            rows.Skip(1).All(r=>!r.Available && r.ButtonLabel=="Unavailable"),"localized volume choices preserve restrictions");
        Need(DriveCenter.Physical(disk).Name.Contains("Disk 8 · Partition 1 · "+disk.Model) &&
            DriveText.Source(status).EndsWith(disk.Model) && DriveText.Source(status with{SourceKind="image"})==disk.ToString(),
            "device labels keep user data intact");

        int scans=0,attempts=0;
        var active=new List<DriveStatus>();
        DriveCenter Manager()=>new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>(active.ToArray()),letters:()=>['U','V'])
        {
            HomeOps=new(_=>{scans++;return Task.FromResult(new AvailableDisks([disk],1));},
                (_,_,_,_)=>{attempts++;throw new InvalidOperationException();},
                (_,_)=>{attempts++;throw new InvalidOperationException();},_=>attempts++),
            ShowActivated=false,ShowInTaskbar=false,Opacity=0,
            WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000
        };
        UiLanguage.Start([],zh);
        var zhManager=Manager();
        zhManager.Width=710;
        zhManager.Height=490;
        zhManager.EnableBrowser(()=>{});
        zhManager.ShowHome(true);
        zhManager.Show();
        try
        {
            await Until(()=>zhManager.Actions.IsEnabled && zhManager.IsVisible,"Chinese drive manager");
            await OpeningChecks(zhManager,status);
            await DeviceCloseWait(zhManager);
        }
        finally
        {
            zhManager.Close();
            UiLanguage.Start([],en);
        }
        var win=Manager();
        void KeyDown(Key key)
        {
            var ev=new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(win)!,Environment.TickCount,key)
            {
                RoutedEvent=Keyboard.PreviewKeyDownEvent,Source=win
            };
            win.RaiseEvent(ev);
            Need(ev.Handled,"handled "+key);
        }
        win.EnableBrowser(()=>{});
        win.ShowHome(true);
        win.Show();
        try
        {
            await Until(()=>win.Actions.IsEnabled && win.IsVisible,"drive manager ready");
            Need(scans==0 && win.FindDisks.Content as string=="Find disks" && win.Title.Contains("My drives") &&
                win.ChangeView.Content as string=="Advanced","English, offline startup");
            await CenterSnap(win,"home-en");
            win.Width=710;
            win.Height=490;
            await CenterSnap(win,"home-en-small");
            string previous=win.Notice.Text;
            await OpeningChecks(win,status);
            await DeviceCloseWait(win);
            win.Notice.Text=previous;
            var first=new TaskCompletionSource<DriveStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            IProgress<NativeSaveStep>? listener=null;
            DriveStatus? confirmed=null;
            var disconnect=win.WatchDisconnect('T',p=>{listener=p;return first.Task;},s=>
            {
                confirmed=s;
                win.Notice.Text="Done";
                return Task.CompletedTask;
            });
            Need(win.Notice.Text.Contains("open files on T:") && listener!=null,"waiting for the worker");
            listener!.Report(NativeSaveStep.CheckingFiles);
            await Until(()=>win.Notice.Text.Contains("saving changes on T:"),"saving in English");
            listener.Report(NativeSaveStep.VerifyingImage);
            await Until(()=>win.Notice.Text.Contains("Keep the drive connected"),"image verification notice");
            await Until(()=>win.Elapsed.IsVisible && win.Elapsed.Text.Length>=5,"independent elapsed clock");
            Need(!disconnect.IsCompleted && confirmed==null && !win.Notice.Text.Contains("saved") &&
                !win.Actions.IsEnabled && !win.Cancel.IsVisible && win.Busy.IsVisible,
                "notice cannot complete, cancel or reenter the operation");
            await CenterSnap(win,"home-en-verifying");
            first.SetResult(status);
            await disconnect;
            Need(confirmed==status && win.Actions.IsEnabled && !win.Busy.IsVisible,"final status returned");
            listener.Report(NativeSaveStep.CheckingFiles);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Need(win.Notice.Text=="Done","a queued notice never hides the result");
            confirmed=null;
            var error=new System.IO.IOException("Test refusal");
            await win.WatchDisconnect('T',p=>{listener=p;return Task.FromException<DriveStatus>(error);},
                s=>{confirmed=s;return Task.CompletedTask;});
            string refused=win.Notice.Text;
            Need(confirmed==null && refused.Contains("Test refusal") && win.Actions.IsEnabled,
                "failed close returns to the manager without confirmation");
            listener.Report(NativeSaveStep.VerifyingImage);
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
            Need(win.Notice.Text==refused,"a queued notice never hides a refusal");
            win.Notice.Text=previous;
            active.Add(status);
            await win.FindHomeDisks();
            var row=win.HomeDisks.Items.Cast<HomeDisk>().Single();
            var card=win.Cards.Items.Cast<DriveCard>().Single();
            Need(scans==1 && row.Title==disk.Model && row.Action.Contains("File Explorer") &&
                row.OpenLabel=="Open in Explorer" && card.Mode=="Read-only" && card.Volume==label &&
                card.StopLabel=="Disconnect safely" && card.Technical.Contains(status.SessionId.ToString("D")) &&
                win.ScanNote.Text.Contains("safely"),"user names, warnings, accessibility and drive identity");
            await CenterSnap(win,"home-en-disks");
            var selection=win.OpenHomeDisk(row);
            await Until(()=>win.Volumes.IsVisible || selection.IsCompleted,"existing drive prompt");
            Need(!selection.IsCompleted && win.VolumePrompt.Text.Contains("Check the letter") &&
                win.VolumeRows.Items.Cast<HomeVolume>().First().Title.Contains(label),"existing drive prompt in English");
            await CenterSnap(win,"home-en-choose");
            Need(win.Cancel.Content as string=="Cancel","visible cancel command");
            KeyDown(Key.Escape);
            await selection;
            Need(attempts==0 && !win.Volumes.IsVisible && win.Notice.Text.Contains("Canceled"),"cancel cannot open anything");
            active[0]=status with{DeniedDataRequests=1};
            KeyDown(Key.F5);
            await Until(()=>win.Actions.IsEnabled && win.Cards.Items.Cast<DriveCard>().Single().Warning.Contains("check your copies"),
                "F5 refreshes the existing drive warning");
            Need(scans==1 && attempts==0,"no new disk discovery or open on refresh");
            Click(win.ChangeView);
            Need(!win.Everyday && win.ChangeView.Content as string=="Home" &&
                win.Cards.Items.Cast<DriveCard>().Single().Details.Contains("Disk 8 · Partition 1"),"English advanced tools");
            await CenterSnap(win,"advanced-en-small");
            Click(win.ChangeView);
            win.Scroll.ScrollToBottom();
            await CenterSnap(win,"home-en-cards");
            var editing=status with{ReadOnly=false,WorkspaceName="Photos.apfswork",WorkspaceFreeBytes=1_000_000_000};
            win.ShowInventory([editing],[]);
            var local=win.Cards.Items.Cast<DriveCard>().Single();
            Need(local.LocalState.Contains("About 1 GB available for edits") &&
                local.LocalState.Contains("Photos.apfswork") && card.LocalState=="","separate edit and disk capacity");
            win.Scroll.ScrollToBottom();
            await CenterSnap(win,"home-en-local-space");
        }
        finally{win.Close();}
        Console.WriteLine("PASS  localized manager and volume choices with inert disks and no drive operations");
    }
}

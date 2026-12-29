using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // The manager and dispatcher are real. All worker, inventory and shell
    // operations are inert. Never try a live drive if this simulation fails.
    static async Task DeviceOpeningChecks(string run,DriveStatus ended,Target target,DeviceVolume selected)
    {
        bool initial=UiLanguage.English;
        try
        {
            foreach(bool english in new[]{false,true})
            {
                string lang=english?"en":"zh";
                UiLanguage.Start(["--lang",lang],CultureInfo.CurrentUICulture);
                var active=ended with{WorkspaceSha256=null};
                var receipt=DeviceWorkspaceReceipt.Capture(ended);
                string log=Path.Combine(Root,"scratch",active.WorkspaceName!);
                string index=DeviceWorkspaces.CompanionIndex(selected.VolumeId,log);
                var request=receipt.Reopen(target,selected.VolumeId,'T',index,log);
                int scans=0,launches=0;
                var drives=new List<DriveStatus>();
                var reveal=new List<string>();
                var checkedList=new TaskCompletionSource<DriveStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                var w=new DriveCenter(list:_=>Task.FromResult<IReadOnlyList<DriveStatus>>(drives.ToArray()),letters:()=>['T'])
                {
                    HomeOps=new(_=>{scans++;return Task.FromResult(new AvailableDisks([target],0));},
                        (_,_,_,_)=>throw new Exception("read-only fallback"),(_,_)=>checkedList.Task,reveal.Add),
                    ShowInTaskbar=false,ShowActivated=false,Opacity=0,WindowStartupLocation=WindowStartupLocation.Manual,
                    Left=-32000,Top=-32000,Width=700,Height=510
                };
                w.ShowHome(true);
                try
                {
                    w.Show();
                    await Until(()=>w.IsVisible && w.Actions.IsEnabled && w.RefreshStamp.Text.Length>0,"inert device list");
                    foreach(string action in new[]{"cancel","reject","connect"})
                    {
                        await w.FindHomeDisks();
                        var disk=w.HomeDisks.Items.Cast<HomeDisk>().Single();
                        var reply=new TaskCompletionSource<DriveStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                        CancellationToken opening=default;
                        IProgress<string>? feed=null;
                        var start=w.ConnectDeviceEdits(request,disk,(r,token,updates)=>
                        {
                            Need(ReferenceEquals(r,request),"exact selected request");
                            launches++;
                            opening=token;
                            feed=updates;
                            return reply.Task;
                        });
                        await Until(()=>feed!=null,"pending device edits");
                        Need(!w.Actions.IsEnabled && w.Busy.IsIndeterminate && w.Notice.Text==DriveText.CheckDevice,
                            "pending at launch");
                        feed!.Report("请在 Windows 提示时确认只读访问设备。");
                        await Until(()=>w.Notice.Text==DriveText.BridgeHint,"read access explanation");
                        feed.Report("正在读取分区索引  ·  31%");
                        await Until(()=>w.Busy.Value==31 && !w.Busy.IsIndeterminate,"table pass");
                        Need(w.Notice.Text==DriveText.OpeningPass('T',NativePreparationStep.CheckingPartitionIndex,31) &&
                            w.Notice.Text.Contains(english?"disk index":"硬盘索引"),"index stays separate from file changes");
                        if(action=="cancel")
                        {
                            Click(w.Cancel);
                            feed.Report("正在读取分区索引  ·  99%");
                            await Dispatcher.Yield(DispatcherPriority.Background);
                            Need(opening.IsCancellationRequested && !w.Cancel.IsEnabled &&
                                w.Busy.IsIndeterminate && w.Notice.Text==DriveText.Stopping,"late device report after cancel");
                            reply.SetCanceled(opening);
                            await start;
                            Need(w.Actions.IsEnabled && !w.Busy.IsVisible && reveal.Count==0,"canceled without opening");
                            continue;
                        }
                        foreach(var unknown in new[]{"private path  ·  21%","正在读取本机改动  ·  091%",
                            "正在写入独立的新镜像  ·  57%","正在再次读取本机改动  ·  66%",
                            "正在将本地工作区接入 Windows U: …"})
                        {
                            feed.Report(unknown);
                            await Dispatcher.Yield(DispatcherPriority.Background);
                            Need(w.Busy.IsIndeterminate && w.Notice.Text==DriveText.CheckDevice,
                                "only allow this device's phases and letter");
                        }
                        feed.Report("正在核对 APFS 检查点和卷身份…");
                        await Until(()=>w.Notice.Text.Contains(english?"selected volume":"所选卷"),"current version");
                        feed.Report("正在读取本机改动  ·  67%");
                        await Until(()=>w.Busy.Value==67 && !w.Busy.IsIndeterminate,"local journal read");
                        Need(w.Notice.Text==DriveText.OpeningPass('T',NativePreparationStep.CheckingEdits,67),
                            "distinct local changes pass");
                        if(action=="connect")await CenterSnap(w,Path.Combine(run,"edit-progress-"+lang));
                        feed.Report("正在读取本机改动  ·  100%");
                        await Until(()=>w.Notice.Text.EndsWith("100%") && w.Busy.IsIndeterminate,"pass ended");
                        Need(!start.IsCompleted && reveal.Count==0 && w.Cards.Items.Count==0,
                            "progress cannot open or confirm the drive");
                        if(action=="reject")reply.SetException(new IOException("Synthetic mismatch"));
                        else
                        {
                            drives.Add(active);
                            reply.SetResult(active);
                            await Until(()=>w.Notice.Text==DriveText.ConfirmingDrive('T') &&
                                w.Cards.Items.Count==1,"pending shell check");
                            feed.Report("正在读取本机改动  ·  99%");
                            await Dispatcher.Yield(DispatcherPriority.Background);
                            Need(w.Notice.Text==DriveText.ConfirmingDrive('T') && reveal.Count==0,
                                "late progress cannot skip inventory confirmation");
                            checkedList.SetResult(active);
                        }
                        await start;
                        string outcome=w.Notice.Text;
                        feed.Report("正在读取分区索引  ·  49%");
                        await Dispatcher.Yield(DispatcherPriority.Background);
                        Need(!w.Busy.IsVisible && w.Actions.IsEnabled && w.Notice.Text==outcome &&
                            (action=="reject"?outcome.Contains("Synthetic mismatch") && reveal.Count==0:
                                outcome==DriveText.DeviceExplorer('T') && reveal.SequenceEqual([active.Root])),
                            "final result cannot be replaced by late reports");
                    }
                    Need(scans==3 && launches==3 && reveal.Count==1,"one reveal after three explicit requests");
                }
                finally{w.Close();}
            }
        }
        finally{UiLanguage.Start(["--lang",initial?"en":"zh"],CultureInfo.CurrentUICulture);}
        Console.WriteLine("PASS  device opening passes, stale reports, cancellation, refusal and verified shell handoff");
    }
}

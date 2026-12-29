using Apfs.Device;
using Apfs.Desktop;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Process observations here are synthetic. The only interaction with the
    // device page is listing and selecting targets. Never click OpenDevice.
    static async Task HelperUiChecks()
    {
        // Keep unresolved observations in their original window. No reset
        // hook for production safety warnings is needed by these tests.
        var prior=w;
        try
        {
            w=new MainWindow{ShowInTaskbar=false,ShowActivated=false,Opacity=0,
                WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000};
            w.Show();
            await SetSize(1190,786);
            await HelperTransitions();
        }
        finally{w=prior;}
    }

    static async Task HelperTransitions()
    {
        string device="Archive Photography External SSD · 磁盘 7 · 分区 2";
        var target=new Target(7,2,"Archive Photography External SSD","USB",512,4_000_000_000_000,
            1048576,2_000_000_000_000,new("790378e9-b4df-4689-98de-52f29002c3d8"),new("f4238364-2580-46b8-b0a5-bb9997672f02"));
        Need(w.Reader==null && !w.Veil.IsVisible && w.HomePage.IsVisible,"detached home");
        w.ShowDevices([target]);
        var stale=(Button)w.Devices.Children[0];
        Click(stale);
        Need(w.OpenDevice.IsEnabled,"synthetic choice available");
        w.ClearInterruptedDevice();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(!w.OpenDevice.IsEnabled && w.Devices.Children.Count==0 && w.HomeSubtitle.Text.Contains("重新检测"),
            "clear identity after standby");
        await Snap("power-interrupted");
        w.ShowDevices([target]);
        Click(stale);
        Need(!w.OpenDevice.IsEnabled,"no implicit reconnect or stale button");
        Click((Button)w.Devices.Children[0]);
        Need(w.OpenDevice.IsEnabled,"explicit fresh choice");
        w.ShowDevices([]);

        var pending=new TaskCompletionSource<HelperExitStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var detached=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int disposed=0;
        var operation=w.FinishHelper(device,pending.Task,()=>
        {
            Interlocked.Increment(ref disposed);
            detached.TrySetResult(!w.Dispatcher.CheckAccess());
        });
        await Dialog("正在关闭物理盘连接");
        Need(await detached.Task.WaitAsync(TimeSpan.FromSeconds(5)) && !operation.IsCompleted && disposed==1,
            "release is off dispatcher and does not imply process exit");
        pending.SetResult(HelperExitStatus.Confirmed);
        Need(await operation && !w.Veil.IsVisible,"confirmed helper leaves no warning");

        async Task Warning(Task<HelperExitStatus> evidence,bool leave=false,bool quit=false,bool releaseError=false)
        {
            var result=w.FinishHelper(device,evidence,
                releaseError?()=>throw new IOException("模拟关闭失败"):null,leave);
            await Dialog(releaseError?"关闭物理盘时遇到问题":"尚未确认读取助手退出");
            var lines=Rendered<TextBlock>(w.ModalContent).Select(x=>x.Text).ToArray();
            Need(lines.Any(x=>x.Contains("请勿直接拔线") && x.Contains("Windows")) &&
                Rendered<TextBox>(w.ModalContent).Any(x=>x.Text==device) &&
                (w.ModalButtons.Children.Count==(leave?2:1)),"explicit physical exit warning and action scope");
            if(leave && !quit)
            {
                await Snap("helper-unconfirmed");
                await Smallest("helper-unconfirmed",w.ModalButtons,w.DialogViewport,w.Dismiss);
            }
            Action(leave?quit?"仍然关闭程序":"返回":"知道了");
            Need((await result)==quit && !w.Veil.IsVisible,"inconclusive evidence never grants an automatic close");
        }
        var paused=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changing=w.ChangeSource(()=>paused.Task);
        bool nested=false;
        await w.ChangeSource(()=>{nested=true;return Task.CompletedTask;});
        w.Close();w.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.IsVisible && !nested && !changing.IsCompleted && !w.Veil.IsVisible,
            "rapid repeated close and open cannot bypass a pending release");
        paused.SetResult();
        await changing;

        await Warning(Task.FromResult(HelperExitStatus.TimedOut),true);
        w.Close();
        await Dialog("仍有连接未确认关闭");
        Action("返回");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Need(w.IsVisible && !w.Veil.IsVisible,"unconfirmed helper retained after a second close");
        const string other="Second physical connection";
        Need(await w.FinishHelper(other,Task.FromResult(HelperExitStatus.Confirmed)),"unrelated confirmation");
        var leaving=w.FinishHelper(other,Task.FromResult(HelperExitStatus.Confirmed),leaving:true);
        await Dialog("仍有连接未确认关闭");
        Need(Rendered<TextBox>(w.ModalContent).Any(x=>x.Text==device),"second confirmation cannot cover the first");
        Action("返回");Need(!await leaving,"return preserves unconfirmed connection");
        await Warning(Task.FromResult(HelperExitStatus.Unconfirmed),true,true);
        await Warning(Task.FromException<HelperExitStatus>(new IOException("模拟观察异常")));
        await Warning(Task.FromCanceled<HelperExitStatus>(new(true)));
        await Warning(Task.FromResult(HelperExitStatus.Confirmed),releaseError:true);
        var never=new TaskCompletionSource<HelperExitStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bounded=await MainWindow.ObserveHelper(never.Task,null).WaitAsync(TimeSpan.FromSeconds(12));
        Need(bounded.Status==HelperExitStatus.TimedOut && !bounded.Confirmed,"physical helper observation is bounded");
        never.TrySetResult(HelperExitStatus.Confirmed);
        Need(!bounded.Confirmed,"late observation cannot change shown result");
        w.Close();await Dialog("仍有连接未确认关闭");
        Need(Rendered<TextBox>(w.ModalContent).Any(x=>x.Text=="5 次"),"one warning per failed closing");
        await Snap("helper-retained");
        Action("仍然关闭程序");
        await Until(()=>!w.IsVisible,"explicit close with unresolved observations");
        Console.WriteLine("PASS  WPF suspended device retirement, off-UI release, confirmed, unconfirmed, timed out, canceled and error states");
        Console.WriteLine("PASS  WPF pending transition, double close, repeated warning and cross-session evidence");
    }
}

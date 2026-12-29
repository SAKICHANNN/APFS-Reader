using System.IO;
using System.Windows;
using System.Windows.Threading;
using Apfs.Desktop;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // Drive detection is injected so even a regression cannot inspect a disk.
    static async Task OfflineStart()
    {
        string sample=Path.Combine(AppContext.BaseDirectory,"Demo.apfs");
        Need(File.Exists(sample),"known local demo");
        foreach(string[] args in new string[][]{["--demo"],["--image",sample],[sample],["--unknown"]})
        {
            int scans=0;
            var window=new MainWindow
            {
                InspectDevices=_=>
                {
                    Interlocked.Increment(ref scans);
                    throw new IOException("Synthetic inventory unavailable");
                },
                ShowInTaskbar=false,ShowActivated=false,Opacity=0,
                WindowStartupLocation=WindowStartupLocation.Manual,Left=-32000,Top=-32000
            };
            window.Show();
            try
            {
                await window.InitializeAsync(args);
                await window.PendingListing;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                if(args[0]=="--unknown")
                    Need(window.Reader==null && window.Notification.IsVisible,"invalid argument stays offline");
                else
                {
                    Need(window.Reader is {Device:null,Mount:null} && window.Current!=null &&
                        window.BrowserPage.IsVisible,"demo or file opens without a mount or device");
                    Click(window.HomeButton);
                }
                Need(scans==0 && !window.WatchingDevices && window.DeviceBadge.Text=="离线启动" &&
                    window.DeviceName.Text=="设备清单尚未加载" && window.DeviceName.ToolTip as string==window.DeviceName.Text &&
                    window.HomePage.IsVisible && !window.OpenDevice.IsVisible &&
                    window.RefreshButton.IsEnabled,"offline status survives navigation");
                Click(window.RefreshButton);
                await Until(()=>Volatile.Read(ref scans)>0 && window.RefreshButton.IsEnabled,"requested inventory returned");
                Need(window.WatchingDevices && window.DeviceBadge.Text=="检测未完成" && !window.OpenDevice.IsVisible,
                    "manual refresh leaves offline mode and reports the simulated error");
            }
            finally
            {
                window.Close();
                await Until(()=>!window.IsVisible,"offline window closed");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            }
            Need(!window.WatchingDevices,"watcher was released");
        }
        Console.WriteLine("PASS  explicit demo, image, file and invalid starts defer discovery until refresh");
    }
}

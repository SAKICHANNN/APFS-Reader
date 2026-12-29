using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
namespace Apfs.Desktop;

public partial class MainWindow
{
    // Only inventory changes, never a directive to open a device. Wait until
    // Windows has coalesced the disk, partition, and volume announcements.
    readonly DispatcherTimer deviceDelay=new(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(1100)};
    HwndSource? announcements;
    internal bool WatchingDevices=>announcements!=null;
    void ObserveDevices()
    {
        if(announcements!=null || closed)return;
        announcements=PresentationSource.FromVisual(this) as HwndSource;
        if(announcements==null)return;
        announcements.AddHook(WatchedMessage);
        deviceDelay.Tick+=DeviceReady;
        Closed+=(_,_)=>{
            deviceDelay.Stop();
            deviceDelay.Tick-=DeviceReady;
            if(!announcements.IsDisposed)announcements.RemoveHook(WatchedMessage);
            announcements=null;
        };
    }
    IntPtr WatchedMessage(IntPtr hwnd,int msg,IntPtr w,IntPtr data,ref bool handled)
    {
        if(msg==0x219 && w.ToInt64() is 7 or 0x8000 or 0x8004 && !closed && !closing)
        {
            deviceDelay.Stop();
            deviceDelay.Start();
        }
        return IntPtr.Zero;
    }
    async void DeviceReady(object? sender,EventArgs e)
    {
        if(refreshing && !closed)return;
        deviceDelay.Stop();
        if(closed || closing)return;
        await RefreshAsync(false);
        if(!closed && Reader?.Mount?.IsMounted!=true && !LetterChoice.IsDropDownOpen)
            RefreshLetters();
    }
}

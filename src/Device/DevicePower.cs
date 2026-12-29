using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Apfs.Device;

// Only physical sessions register. A callback may arrive during UAC, before
// there is a channel to cancel, so the first transition is latched immediately.
internal sealed class DevicePower:IDisposable
{
    internal const string Message="系统已休眠或恢复，已停止读取。请重新核对磁盘和分区后再打开。";
    const uint DeviceNotifyCallback=2,Suspend=4,ResumeSuspend=7,ResumeAutomatic=18;
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate uint Callback(nint context,uint type,nint setting);
    [StructLayout(LayoutKind.Sequential)]
    struct Subscription { public nint Callback,Context; }
    [DllImport("PowrProf.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint PowerRegisterSuspendResumeNotification(uint flags,ref Subscription recipient,out nint handle);
    [DllImport("PowrProf.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint PowerUnregisterSuspendResumeNotification(nint handle);

    // Never pass a managed object address or a recyclable GCHandle to Windows.
    // A late notification sees a retired key even if native unregistration fails.
    static readonly Callback callback=Notify;
    static readonly ConcurrentDictionary<nint,DevicePower> active=new();
    static long sequence;
    readonly nint key=checked((nint)Interlocked.Increment(ref sequence));
    nint handle;
    int tripped;
    Action? interrupt;
    internal bool Interrupted=>Volatile.Read(ref tripped)!=0;
    internal bool Registered=>active.ContainsKey(key);
    internal uint? UnregisterResult {get;private set;}
    internal void Check()
    {
        if(Interrupted)throw new IOException(Message);
    }
    DevicePower()
    {
        if(!active.TryAdd(key,this))throw new IOException("无法建立独立的系统电源监测。");
    }
    internal static DevicePower Register()
    {
        var watch=new DevicePower();
        try
        {
            var recipient=new Subscription{Callback=Marshal.GetFunctionPointerForDelegate(callback),Context=watch.key};
            uint status=PowerRegisterSuspendResumeNotification(DeviceNotifyCallback,ref recipient,out var handle);
            if(status!=0 || handle==0)
                throw new IOException("无法监测系统休眠和恢复，未打开物理盘。",new Win32Exception((int)status));
            watch.handle=handle;
            watch.Check();
            return watch;
        }
        catch{watch.Dispose();throw;}
    }
    internal static DevicePower ForCheck(out Action<uint> send)
    {
        var watch=new DevicePower();
        var key=watch.key;
        send=type=>Notify(key,type,0);
        return watch;
    }
    internal void Attach(Action stop)
    {
        Volatile.Write(ref interrupt,stop);
        Check();
    }
    static uint Notify(nint context,uint type,nint setting)
    {
        // Do not wait, unregister, close handles or call user code on a
        // power-management thread. A read observes tripped without the worker.
        if(type is Suspend or ResumeAutomatic or ResumeSuspend &&
            active.TryGetValue(context,out var watch) && Interlocked.Exchange(ref watch.tripped,1)==0)
            ThreadPool.UnsafeQueueUserWorkItem(static w=>Volatile.Read(ref w.interrupt)?.Invoke(),watch,false);
        return 0;
    }
    public void Dispose()
    {
        if(!active.TryRemove(key,out _))return;
        Volatile.Write(ref interrupt,null);
        if(handle==0)return;
        uint status=PowerUnregisterSuspendResumeNotification(handle);
        UnregisterResult=status;
        if(status!=0)Trace.TraceWarning("注销系统电源通知失败，已禁用该回调。Windows {0}",status);
    }
}

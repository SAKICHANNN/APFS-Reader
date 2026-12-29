using Apfs.Mount;
using Microsoft.Win32.SafeHandles;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace Apfs.Desktop;

// An absolute filesystem PIDL is data, not a COM interface. Only this owned
// allocation crosses apartments. The UI checks the mount and selection again
// after awaiting preparation, then either selects once or disposes the result.
internal sealed class ExplorerSelection:IDisposable
{
    const int MaxPath=260;
    const uint FileSystem=0x40000000,Link=0x00010000;
    static int preparing;
    sealed class Pidl:SafeHandleZeroOrMinusOneIsInvalid
    {
        public Pidl():base(true){}
        protected override bool ReleaseHandle(){Marshal.FreeCoTaskMem(handle);return true;}
    }
    [DllImport("shell32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SHParseDisplayName(string name,nint context,out Pidl item,uint requested,out uint attributes);
    [DllImport("shell32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool SHGetPathFromIDListEx(Pidl item,[Out] char[] path,uint length,uint options);
    [DllImport("shell32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SHOpenFolderAndSelectItems(Pidl item,uint count,nint children,uint flags);
    [DllImport("ole32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CoInitializeEx(nint reserved,uint flags);
    [DllImport("ole32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern void CoUninitialize();

    readonly struct Apartment:IDisposable
    {
        public Apartment()
        {
            int hr=CoInitializeEx(0,2); // COINIT_APARTMENTTHREADED
            if(hr<0)throw new IOException($"无法初始化资源管理器接口（0x{hr:X8}）。");
        }
        public void Dispose()=>CoUninitialize(); // Balance both S_OK and S_FALSE on this thread.
    }

    delegate int Open(Pidl item,uint count,nint children,uint flags);
    readonly Open open;
    readonly Thread owner;
    readonly CancellationToken request;
    Pidl? item;
    ExplorerSelection(Pidl item,Thread owner,CancellationToken request,Open open)
    {
        this.item=item;this.owner=owner;this.request=request;this.open=open;
    }
    public void Dispose()=>Interlocked.Exchange(ref item,null)?.Dispose();

    // Never normalize a different drive, device prefix, relative component,
    // namespace extension or shortcut into an apparently acceptable target.
    internal static bool IsSafe(char letter,string path)
    {
        if(!char.IsAsciiLetterUpper(letter) || path is not {Length:>3 and <MaxPath} ||
            path[0]!=letter || path[1]!=':' || path[2]!='\\')return false;
        for(int i=3;i<path.Length;i++)
        {
            if(!char.IsSurrogate(path[i]))continue;
            if(!char.IsSurrogatePair(path,i))return false;
            i++;
        }
        foreach(string part in path[3..].Split('\\'))
        {
            if(!MainWindow.SafeDriveName(part))return false;
            int clsid=part.LastIndexOf(".{",StringComparison.Ordinal);
            if(clsid>=0 && Guid.TryParseExact(part.AsSpan(clsid+1),"B",out _))return false;
            if(Path.GetExtension(part).ToUpperInvariant() is ".LNK" or ".URL" or ".WEBSITE" or ".PIF" or ".SCF"
                or ".LIBRARY-MS" or ".SEARCH-MS" or ".SEARCHCONNECTOR-MS" or ".APPREF-MS")return false;
        }
        return true;
    }

    internal static bool WithinMount(string prefix,string path)=>
        prefix.Length is >=2 and <=240 && path.Length>prefix.Length+1 &&
        path.StartsWith(prefix,StringComparison.Ordinal) && path[prefix.Length]=='\\' &&
        IsSafe(prefix[0],path);

    static string PathOf(Pidl id)
    {
        var buffer=new char[MaxPath+1];
        int end=SHGetPathFromIDListEx(id,buffer,(uint)buffer.Length,0)?Array.IndexOf(buffer,'\0'):-1;
        if(end<=0 || end>=MaxPath)
            throw new IOException("资源管理器无法确认此文件系统路径。");
        return new string(buffer,0,end);
    }
    static Pidl Parse(string path,CancellationToken cancel,DriveMount? mount)
    {
        // SFGAO_LINK describes only the final Shell item. Check each prefix
        // before descending. Only a verified WinFsp junction may be
        // traversed. Every ancestor and every catalog component still
        // goes through the ordinary-directory and link checks.
        for(int end=3;end<=path.Length;end++)
        {
            if(end<path.Length && path[end]!='\\')continue;
            cancel.ThrowIfCancellationRequested();
            if(mount is {UsesFolder:true} && end==mount.Root.Length-1)
            {
                mount.Check();
                continue;
            }
            var flags=File.GetAttributes(path[..end]);
            if((flags&(FileAttributes.ReparsePoint|FileAttributes.Device|FileAttributes.Offline))!=0 ||
                (end<path.Length && !flags.HasFlag(FileAttributes.Directory)))
                throw new IOException("路径包含链接、离线项目或无效目录，无法定位。");
        }
        cancel.ThrowIfCancellationRequested();
        if(mount?.UsesFolder==true)mount.Check();
        cancel.ThrowIfCancellationRequested();
        int hr=SHParseDisplayName(path,0,out var id,FileSystem|Link,out uint attributes);
        try
        {
            cancel.ThrowIfCancellationRequested();
            if(hr!=0 || id.IsInvalid)throw new IOException($"资源管理器无法解析所选路径（0x{hr:X8}）。");
            if((attributes&(FileSystem|Link))!=FileSystem || !string.Equals(path,PathOf(id),StringComparison.Ordinal))
                throw new IOException("资源管理器返回的路径与所选项目不一致，已停止定位。");
            if(mount?.UsesFolder==true)mount.Check();
            return id;
        }
        catch{id.Dispose();throw;}
    }

    internal static Task<ExplorerSelection> PrepareAsync(DriveMount mount,string path,CancellationToken cancel)=>
        Prepare(mount.Root[0],path,cancel,SHOpenFolderAndSelectItems,null,mount);

    // No optional native fallback. Checks exercise the same PIDL lifetime and
    // inspect the actual handoff without opening Explorer or the selected file.
    internal static Task<ExplorerSelection> PrepareForCheckAsync(char letter,string path,CancellationToken cancel,
        Func<string,int> mock,Action? prepared=null,DriveMount? mount=null)
    {
        ArgumentNullException.ThrowIfNull(mock);
        return Prepare(letter,path,cancel,(id,count,children,flags)=>
        {
            if(count!=0 || children!=0 || flags!=0)throw new InvalidOperationException("Expected a single item.");
            return mock(PathOf(id));
        },prepared,mount);
    }

    static Task<ExplorerSelection> Prepare(char letter,string path,CancellationToken cancel,Open open,Action? prepared,DriveMount? mount)
    {
        cancel.ThrowIfCancellationRequested();
        if(!IsSafe(letter,path) || mount!=null && !WithinMount(mount.Root[..^1],path))
            throw new IOException(BrowserText.InvalidSelection);
        var owner=Thread.CurrentThread;
        if(owner.GetApartmentState()!=ApartmentState.STA)throw new InvalidOperationException("请从当前窗口发起定位。");
        var result=new TaskCompletionSource<ExplorerSelection>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenRegistration registration=default;
        if(Interlocked.CompareExchange(ref preparing,1,0)!=0)throw new IOException("正在定位上一项，请稍后重试。");
        try
        {
            registration=cancel.Register(()=>result.TrySetCanceled(cancel));
            var thread=new Thread(Worker){IsBackground=true,Name="APFS Reader Shell"};
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch{registration.Dispose();Volatile.Write(ref preparing,0);throw;}
        return result.Task;

        void Worker()
        {
            ExplorerSelection? selection=null;
            Exception? failure=null;
            try
            {
                using var apartment=new Apartment();
                var dispatcher=Dispatcher.CurrentDispatcher;
                _=dispatcher.BeginInvoke(new Action(()=>
                {
                    try
                    {
                        cancel.ThrowIfCancellationRequested();
                        selection=new(Parse(path,cancel,mount),owner,cancel,open);
                        prepared?.Invoke();
                    }
                    catch(Exception ex){failure=ex;}
                    finally{dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);}
                }));
                Dispatcher.Run();
            }
            catch(Exception ex){failure=ex;}
            // Shell parsing is synchronous. Cancellation wakes the awaiting
            // UI immediately but cannot admit a second worker until cleanup.
            registration.Dispose();
            bool canceled=cancel.IsCancellationRequested;
            if(canceled || failure!=null)selection?.Dispose();
            Volatile.Write(ref preparing,0);
            if(canceled)result.TrySetCanceled(cancel);
            else if(failure!=null || selection==null)result.TrySetException(failure??new IOException("定位已中止。"));
            else if(!result.TrySetResult(selection))selection.Dispose();
        }
    }

    // Only the originating UI may authorize the one-shot handoff. The Shell
    // call itself may block. It runs on an owned STA and never uses WPF
    // objects. A canceled waiter cannot admit another Shell call before this
    // one has released the PIDL and uninitialized its apartment.
    internal static bool Busy=>Volatile.Read(ref preparing)!=0;
    internal Task SelectAsync(CancellationToken cancel,Func<bool> mounted)
    {
        ArgumentNullException.ThrowIfNull(mounted);
        if(Thread.CurrentThread!=owner)throw new InvalidOperationException("请在发起定位的窗口确认选择。");
        request.ThrowIfCancellationRequested();
        cancel.ThrowIfCancellationRequested();
        var result=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id=Interlocked.Exchange(ref item,null)??throw new ObjectDisposedException(nameof(ExplorerSelection));
        if(Interlocked.CompareExchange(ref preparing,1,0)!=0)
        {
            id.Dispose();
            throw new IOException("正在定位上一项，请稍后重试。");
        }
        try
        {
            var thread=new Thread(Worker){IsBackground=true,Name="APFS Reader Select"};
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch{id.Dispose();Volatile.Write(ref preparing,0);throw;}
        return result.Task;

        void Worker()
        {
            Exception? failure=null;
            try
            {
                using var apartment=new Apartment();
                request.ThrowIfCancellationRequested();
                cancel.ThrowIfCancellationRequested();
                if(!mounted())throw new IOException("挂载已变化，未定位项目。");
                // cidl=0 selects this item in its parent, including folders.
                int hr=open(id,0,0,0);
                if(hr!=0)throw new IOException($"资源管理器未能定位所选项目（0x{hr:X8}）。");
            }
            catch(Exception ex){failure=ex;}
            finally{id.Dispose();Volatile.Write(ref preparing,0);}
            if(failure is OperationCanceledException canceled)result.TrySetCanceled(canceled.CancellationToken);
            else if(failure!=null)result.TrySetException(failure);
            else result.TrySetResult();
        }
    }
}

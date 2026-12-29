using Apfs.Mount;
using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Apfs.Desktop;

// One explicit request. The caller owns consent, the single-mount/selection
// checks and the APFS object pins until the returned task completes. Its
// readiness callback must not touch the UI or wait for the unmount lock.
internal static class ShellThumbnail
{
    const uint FileSystem=0x40000000,Folder=0x20000000,Link=0x00010000;
    const uint Requested=FileSystem|Folder|Link;
    const uint FileSystemPath=0x80058000,ForceExtraction=4;
    static int busy;

    internal static bool IsSafe(char letter,string path)=>letter is >= 'D' and <= 'Z' &&
        ExplorerSelection.IsSafe(letter,path) && Supported(path);
    internal static bool SafeFolderItem(string prefix,string path)=>prefix.Length>3 &&
        ExplorerSelection.WithinMount(prefix,path) && Supported(path);
    internal static bool IsSafe(DriveMount drive,string path)=>drive.DriveLetter is char c?
        IsSafe(c,path):SafeFolderItem(drive.Root[..^1],path);
    static bool Supported(string path)=>Path.GetExtension(path).ToUpperInvariant() is ".JPG" or ".JPEG" or ".MP4";

    // A type gate only. A valid prefix is not proof the media can be decoded.
    internal static bool MatchesHeader(string path,ReadOnlySpan<byte> prefix,ulong length)
    {
        if(prefix.Length<16 || length<(ulong)prefix.Length)return false;
        switch(Path.GetExtension(path).ToUpperInvariant())
        {
            case ".JPEG":case ".JPG":
                return prefix[0]==0xff && prefix[1]==0xd8 && prefix[2]==0xff;
            case ".MP4":
                if(!prefix[4..8].SequenceEqual("ftyp"u8))return false;
                uint size=BinaryPrimitives.ReadUInt32BigEndian(prefix);
                if(size!=1)return size>=16 && size<=length;
                ulong large=BinaryPrimitives.ReadUInt64BigEndian(prefix[8..]);
                return large>=24 && large<=length;
            default:return false;
        }
    }

    internal static bool SameFile(string path,string? actual,int hr,uint attributes)=>
        hr is 0 or 1 && (attributes&Requested)==FileSystem && string.Equals(path,actual,StringComparison.Ordinal);

    static void Require(int hr,bool valid,string operation)
    {
        if(hr!=0)throw new IOException($"{operation}（0x{hr:X8}）。");
        if(!valid)throw new IOException($"{operation}，Windows 未返回有效结果。");
    }

    // A codec or Shell failure says nothing conclusive about APFS data.
    // Keep the actual HRESULT for diagnosis. Only the UI may offer a retry.
    internal sealed class ExtractionFailure(int hr):IOException(Reason(unchecked((uint)hr)),hr)
    {
        internal bool CanRetry=>unchecked((uint)HResult) is 0x8004B200 or 0x8004B201 or 0x8004B202 or 0x8004B205;
        static string Reason(uint code)=>code switch
        {
            0x8004B200=>"Windows 没有生成缩略图。当前格式可能不受支持，也可能是暂时无法提取。",
            0x8004B201=>"Windows 提取缩略图超时。",
            0x8004B202=>"Windows 暂时无法启动缩略图处理程序。",
            0x8004B205=>"Windows 尚未完成缩略图提取。",
            0x8004B206=>"Windows 已阻止此次提取。请保留现有安全设置。",
            _=>"Windows 未能从这份文件提取缩略图。"
        };
    }

    internal static Task<BitmapSource> ExtractAsync(DriveMount drive,string path,SafeFileHandle file,
        Func<bool> stillMounted,CancellationToken cancel)=>
        ExtractAsync(IsSafe(drive,path),path,file,stillMounted,cancel,
            ()=>drive.UsesFolder?drive.VerifySelectionVolume(cancel):Volume(path));

    internal static Task<BitmapSource> ExtractAsync(char letter,string path,SafeFileHandle file,
        Func<bool> stillMounted,CancellationToken cancel)=>
        ExtractAsync(IsSafe(letter,path),path,file,stillMounted,cancel,()=>Volume(path));

    static Task<BitmapSource> ExtractAsync(bool allowed,string path,SafeFileHandle file,
        Func<bool> stillMounted,CancellationToken cancel,Func<uint> volume)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(stillMounted);
        cancel.ThrowIfCancellationRequested();
        if(!allowed)throw new IOException("仅支持当前挂载下路径明确的 JPEG 或 MP4 文件。");
        var result=new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        if(Interlocked.CompareExchange(ref busy,1,0)!=0)throw new IOException("上一张缩略图仍在处理，请稍后重试。");
        try
        {
            var thread=new Thread(Worker){Name="APFS Reader Thumbnail",IsBackground=true};
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch{Volatile.Write(ref busy,0);throw;}
        return result.Task;

        void Check()
        {
            cancel.ThrowIfCancellationRequested();
            if(!stillMounted())throw new IOException("只读挂载已变化，已停止读取缩略图。");
            cancel.ThrowIfCancellationRequested();
        }
        void Worker()
        {
            BitmapSource? image=null;
            Exception? failure=null;
            try
            {
                Check();
                int hr=CoInitializeEx(0,2); // COINIT_APARTMENTTHREADED
                if(hr<0)throw new IOException($"无法初始化 Windows 缩略图接口（0x{hr:X8}）。");
                try
                {
                    var dispatcher=Dispatcher.CurrentDispatcher;
                    _=dispatcher.BeginInvoke(new Action(()=>
                    {
                        try{image=Extract(path,file,Check,volume);}
                        catch(Exception ex){failure=ex;}
                        finally{dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);}
                    }));
                    Dispatcher.Run();
                }
                finally{CoUninitialize();}
                Check();
            }
            catch(Exception ex){failure=ex;}
            // This synchronous system call cannot be revoked mid-extraction.
            // Do not end the caller's pin lifetime or admit a second worker early.
            Volatile.Write(ref busy,0);
            if(cancel.IsCancellationRequested)result.TrySetCanceled(cancel);
            else if(failure!=null || image==null)result.TrySetException(failure??new IOException("未返回缩略图。"));
            else result.TrySetResult(image);
        }
    }

    static uint Volume(string path)
    {
        var root=path[..3];
        var type=new char[64];
        if(new DriveInfo(root).DriveType!=DriveType.Fixed ||
            !GetVolumeInformationW(root,0,0,out uint serial,out _,out uint flags,type,(uint)type.Length) ||
            serial==0 || (flags&0x80000)==0 || !type.AsSpan().StartsWith("APFS-RO\0"))
            throw new IOException("无法确认本地 APFS 只读盘符。");
        return serial;
    }

    static BitmapSource Extract(string path,SafeFileHandle file,Action check,Func<uint> volume)
    {
        check();
        uint serial=volume();
        check();
        // The caller already checked this handle against the mount's serial,
        // APFS object ID and length. Do not reopen the path for header reads.
        // Windows still resolves the Shell item by name. Recheck around COM.
        const FileAttributes denied=FileAttributes.Directory|FileAttributes.Device|FileAttributes.Offline|
            FileAttributes.ReparsePoint|(FileAttributes)0x00440000; // RECALL_ON_DATA_ACCESS / RECALL_ON_OPEN
        if(file.IsInvalid || GetFileType(file)!=1 || !GetFileInformationByHandle(file,out var info) ||
            info.Serial!=serial || (info.Attributes&(FileAttributes.ReadOnly|denied))!=FileAttributes.ReadOnly)
            throw new IOException("无法确认所选项目为本次挂载中的普通只读文件。");
        check();
        Span<byte> header=stackalloc byte[16];
        if(RandomAccess.Read(file,header,0)!=header.Length || !MatchesHeader(path,header,((ulong)info.SizeHi<<32)|info.SizeLo))
            throw new IOException("文件开头与所选 JPEG 或 MP4 类型不符，已停止提取。");

        void CheckVolume()
        {
            check();
            if(volume()!=serial)throw new IOException("挂载的卷已变化，无法提取缩略图。");
            check();
        }
        IShellItem? item=null;
        IThumbnailCache? cache=null;
        ISharedBitmap? shared=null;
        try
        {
            CheckVolume();
            int hr=SHCreateItemFromParsingName(path,0,typeof(IShellItem).GUID,out item);
            Require(hr,item!=null,"Windows 无法解析所选文件");
            check();
            hr=item!.GetDisplayName(FileSystemPath,out string actual);
            Require(hr,actual!=null,"Windows 未返回文件路径");
            check();
            // S_FALSE is expected when only FILESYSTEM matches the mask.
            hr=item.GetAttributes(Requested,out uint flags);
            if(!SameFile(path,actual,hr,flags))throw new IOException("Windows 返回的路径或项目类型与所选文件不符。");
            check();
            var clsid=new Guid("50EF4544-AC9F-4A8E-B21B-8A26180DB13F");
            hr=CoCreateInstance(clsid,0,1,typeof(IThumbnailCache).GUID,out cache);
            Require(hr,cache!=null,"无法使用 Windows 缩略图服务");
            CheckVolume();
            // Only the cache client is in-process. Do not opt into
            // WTS_EXTRACTINPROC, use GetImage, retry or fall back to an icon.
            hr=cache!.GetThumbnail(item,256,ForceExtraction,out shared,0,0);
            CheckVolume();
            if(hr!=0 || shared==null)throw new ExtractionFailure(hr);
            hr=shared!.GetSharedBitmap(out nint bitmap);
            Require(hr,bitmap!=0,"无法取得缩略图位图");
            check();
            return CopyBitmap(bitmap);
        }
        finally
        {
            // The HBITMAP is borrowed. Finish the independent pixel copy
            // before releasing the interface, never delete the shared bitmap.
            if(shared!=null)Marshal.ReleaseComObject(shared);
            if(cache!=null)Marshal.ReleaseComObject(cache);
            if(item!=null)Marshal.ReleaseComObject(item);
        }
    }

    internal static BitmapSource CopyBitmap(nint bitmap)
    {
        int size=Marshal.SizeOf<Bitmap>();
        if(bitmap==0 || GetObjectW(bitmap,size,out var bm)!=size || bm.Width is <1 or >2048 || bm.Height is <1 or >2048)
            throw new IOException("Windows 返回的缩略图尺寸无效。");
        // Ask GDI for top-down, tightly packed BGRX. A provider's unused
        // high byte may be zero. It must not become opacity or premultiply RGB.
        var format=new BitmapInfo{Size=40,Width=bm.Width,Height=-bm.Height,Planes=1,Bits=32};
        int stride=bm.Width*4;
        var pixels=new byte[stride*bm.Height];
        nint dc=CreateCompatibleDC(0);
        if(dc==0)throw new IOException("无法创建缩略图绘图环境。");
        try
        {
            if(GetDIBits(dc,bitmap,0,(uint)bm.Height,pixels,ref format,0)!=bm.Height)
                throw new IOException("未能完整复制缩略图。");
        }
        finally{DeleteDC(dc);}
        var copy=BitmapSource.Create(bm.Width,bm.Height,96,96,PixelFormats.Bgr32,null,pixels,stride);
        copy.Freeze();
        return copy;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HandleInfo
    {
        public FileAttributes Attributes;
        public uint CreatedLo,CreatedHi,AccessLo,AccessHi,WriteLo,WriteHi,Serial,SizeHi,SizeLo,Links,IdHi,IdLo;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Bitmap
    {
        public int Type,Width,Height,Stride;
        public ushort Planes,Bits;
        public nint Data;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo
    {
        public uint Size;
        public int Width,Height;
        public ushort Planes,Bits;
        public uint Compression,ImageSize;
        public int Xppm,Yppm;
        public uint Used,Important,Color;
    }

    // Windows SDK ShObjIdl_core.h and thumbcache.h. Preserve the original
    // HRESULTs and the vtable order, including the first two unused slots.
    [ComImport,Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellItem
    {
        [PreserveSig]int BindToHandler(nint context,in Guid handler,in Guid iid,out nint value);
        [PreserveSig]int GetParent(out nint parent);
        [PreserveSig]int GetDisplayName(uint kind,[MarshalAs(UnmanagedType.LPWStr)]out string name);
        [PreserveSig]int GetAttributes(uint mask,out uint attributes);
    }
    [ComImport,Guid("F676C15D-596A-4CE2-8234-33996F445DB1"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IThumbnailCache
    {
        [PreserveSig]int GetThumbnail(IShellItem item,uint size,uint flags,out ISharedBitmap? shared,nint returnedFlags,nint id);
    }
    [ComImport,Guid("091162A4-BC96-411F-AAE8-C5122CD03363"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISharedBitmap
    {
        [PreserveSig]int GetSharedBitmap(out nint bitmap);
    }

    [DllImport("ole32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CoInitializeEx(nint reserved,uint flags);
    [DllImport("ole32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern void CoUninitialize();
    [DllImport("ole32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CoCreateInstance(in Guid clsid,nint outer,uint context,in Guid iid,out IThumbnailCache? cache);
    [DllImport("shell32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SHCreateItemFromParsingName(string path,nint context,in Guid iid,out IShellItem? item);
    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool GetVolumeInformationW(string root,nint label,uint labelSize,out uint serial,out uint maxLength,
        out uint flags,[Out] char[] type,uint typeSize);
    [DllImport("kernel32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern uint GetFileType(SafeFileHandle file);
    [DllImport("kernel32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file,out HandleInfo info);
    [DllImport("gdi32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetObjectW(nint bitmap,int size,out Bitmap value);
    [DllImport("gdi32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll",ExactSpelling=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetDIBits(nint dc,nint bitmap,uint start,uint lines,[Out] byte[] pixels,ref BitmapInfo format,uint usage);
}

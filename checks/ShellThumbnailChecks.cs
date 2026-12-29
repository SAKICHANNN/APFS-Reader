using Apfs.Desktop;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Apfs.DesktopTests;

internal static partial class Program
{
    // No drive, Shell or decoder. Every worker must stop before it can open a path.
    static async Task ShellThumbnailLogic()
    {
        const string path=@"R:\DCIM\样片 🌊.jpg";
        static void Assert(bool condition,string why)
        {
            if(!condition)throw new InvalidOperationException(why);
        }
        static async Task Reject<T>(Func<Task> work,string why) where T:Exception
        {
            try{await work().WaitAsync(TimeSpan.FromSeconds(5));}
            catch(T){return;}
            throw new InvalidOperationException(why);
        }
        foreach(string good in new[]{path,@"R:\a.JpEg",@"R:\a.MP4",@"R:\a\"+new string('x',250)+".jpg"})
            Assert(ShellThumbnail.IsSafe('R',good),"unsupported normal path");
        foreach(string bad in new[]{"",@"R:\",@"C:\a.jpg",@"r:\a.jpg",@"S:\a.jpg",@"R:a.jpg",@"R:/a.jpg",
            @"\\?\R:\a.jpg",@"\\server\share\a.jpg",@"R:\b.lNk\a.jpg",@"R:\a.jpg.lnk",@"R:\a.mp4.url",
            @"R:\a.jpg:stream.mp4",@"R:\NUL.jpeg",@"R:\.\a.jpg",@"R:\a\..\b.jpg",@"R:\a. \b.jpg",
            @"R:\b.jpg.",@"R:\a.jpg ",@"R:\b.jpe",@"R:\a.png",@"R:\a.mp4.exe",@"R:\app.exe",
            "R:\\a\u202ej.jpg","R:\\a\0.jpg","R:\\a\ud800.jpg",@"R:\a\"+new string('x',251)+".jpg"})
            Assert(!ShellThumbnail.IsSafe('R',bad),"unsafe media path");
        Assert(!ShellThumbnail.IsSafe('C',@"C:\a.jpg") && !ShellThumbnail.IsSafe('r',@"r:\a.jpg"),"unsafe letter");

        const string prefix=@"C:\Example\APFS Reader 0123456789abcdef0123456789abcdef";
        Assert(ShellThumbnail.SafeFolderItem(prefix,prefix+@"\Album\Sample.JpG") &&
            ShellThumbnail.SafeFolderItem(prefix,prefix+@"\旅途.MP4"),"verified folder path form");
        foreach(string outside in new[]{prefix+"2\\File.jpg",prefix+"\\s.lnk\\Image.jpg",prefix+"\\..\\Image.jpg",
            prefix+"\\Album\\File.png",prefix+"\\Data:Photo.jpg",path,@"C:\Example\Other.jpg"})
            Assert(!ShellThumbnail.SafeFolderItem(prefix,outside),"unsafe folder thumbnail");
        Assert(!ShellThumbnail.SafeFolderItem("C:",@"C:\Example\Other.jpg"),"no system drive fallback");

        byte[] jpeg=[255,216,255,224,0,16,74,70,73,70,0,1,2,0,0,1];
        byte[] mp4=[0,0,0,32,102,116,121,112,105,115,111,109,0,0,2,0];
        Assert(ShellThumbnail.MatchesHeader(path,jpeg,32768) &&
            ShellThumbnail.MatchesHeader("a.jpeg",jpeg,16) && ShellThumbnail.MatchesHeader("a.Mp4",mp4,65536),
            "valid JPEG/MP4 prefix rejected");
        Assert(!ShellThumbnail.MatchesHeader("a.jpeg",mp4,65536) && !ShellThumbnail.MatchesHeader("a.mp4",jpeg,32768)
            && !ShellThumbnail.MatchesHeader("a.txt",jpeg,32768) && !ShellThumbnail.MatchesHeader(path,jpeg[..15],32768)
            && !ShellThumbnail.MatchesHeader(path,jpeg,15) && !ShellThumbnail.MatchesHeader("a.mp4",mp4,31),
            "inconsistent media prefix admitted");
        jpeg[2]=0;
        Assert(!ShellThumbnail.MatchesHeader(path,jpeg,100),"malformed JPEG marker");
        mp4[3]=0;
        Assert(!ShellThumbnail.MatchesHeader("a.mp4",mp4,65536),"open-ended ftyp");
        mp4[3]=1;
        Array.Clear(mp4,8,8);
        mp4[15]=24;
        Assert(ShellThumbnail.MatchesHeader("a.mp4",mp4,32) && !ShellThumbnail.MatchesHeader("a.mp4",mp4,23),
            "extended MP4 atom size");
        mp4[4]=0;
        Assert(!ShellThumbnail.MatchesHeader("a.mp4",mp4,32),"absent ftyp accepted");

        const uint fs=0x40000000;
        Assert(ShellThumbnail.SameFile(path,path,1,fs) && ShellThumbnail.SameFile(path,path,0,fs)
            && !ShellThumbnail.SameFile(path,path.ToUpperInvariant(),1,fs) && !ShellThumbnail.SameFile(path,null,1,fs)
            && !ShellThumbnail.SameFile(path,path,-1,fs) && !ShellThumbnail.SameFile(path,path,1,0)
            && !ShellThumbnail.SameFile(path,path,0,fs|0x20000000) && !ShellThumbnail.SameFile(path,path,0,fs|0x10000),
            "Shell identity or item kind");

        using var neverRead=new Microsoft.Win32.SafeHandles.SafeFileHandle(0,false);
        static bool Unexpected()=>throw new InvalidOperationException("unexpected worker");
        await Reject<IOException>(()=>ShellThumbnail.ExtractAsync('R',path+".lnk",neverRead,Unexpected,default),"invalid path reached worker");
        await Reject<OperationCanceledException>(()=>ShellThumbnail.ExtractAsync('R',path,neverRead,Unexpected,new(true)),"pre-cancel");
        await Reject<ArgumentNullException>(()=>ShellThumbnail.ExtractAsync('R',path,neverRead,null!,default),"missing gate");
        using var cancel=new CancellationTokenSource();
        using var blocked=new ManualResetEventSlim();
        var started=new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending=ShellThumbnail.ExtractAsync('R',path,neverRead,()=>
        {
            started.TrySetResult(Thread.CurrentThread);
            if(!blocked.Wait(10000))throw new TimeoutException();
            return false;
        },cancel.Token);
        try
        {
            var worker=await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert(worker.IsBackground && worker.GetApartmentState()==ApartmentState.STA,"not a background STA");
            cancel.Cancel();
            Assert(!pending.IsCompleted,"caller could release pins during cancellation");
            await Reject<IOException>(()=>ShellThumbnail.ExtractAsync('R',path,neverRead,Unexpected,default),"two workers");
        }
        finally{blocked.Set();}
        await Reject<OperationCanceledException>(()=>pending,"discard canceled result");
        await Reject<IOException>(()=>ShellThumbnail.ExtractAsync('R',path,neverRead,()=>false,default),"stopped mount");
        await Reject<InvalidOperationException>(()=>ShellThumbnail.ExtractAsync('R',path,neverRead,Unexpected,default),"worker slot leaked");
    }

    // A 3x2 bottom-up DIB with distinct BGR triples and undefined alpha.
    // Release its storage on the creating STA before reading the frozen copy.
    static async Task ShellThumbnailChecks()
    {
        await ShellThumbnailLogic();
        var ready=new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>
        {
            try{ready.SetResult(SyntheticThumbnail.Copy());}
            catch(Exception ex){ready.SetException(ex);}
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var image=await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Need(image.IsFrozen && image.PixelWidth==3 && image.PixelHeight==2 && image.Format==PixelFormats.Bgr32,
            "thumbnail dimensions, opacity and cross-thread freeze");
        byte[] pixels=new byte[24];
        image.CopyPixels(pixels,12,0);
        for(int i=0;i<6;i++)
        {
            int offset=((i+3)%6)*4;
            Need(pixels.AsSpan(i*4,3).SequenceEqual(SyntheticThumbnail.Pixels.AsSpan(offset,3)),
                "thumbnail row order, ownership and RGB channels");
        }
    }

    static class SyntheticThumbnail
    {
        internal static readonly byte[] Pixels=[250,5,3,0,4,44,210,127,0,255,0,255,2,7,254,1,91,74,61,0,6,5,4,255];
        [DllImport("gdi32.dll",ExactSpelling=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern nint CreateDIBSection(nint dc,[In] uint[] info,uint usage,out nint data,nint section,uint offset);
        [DllImport("gdi32.dll",ExactSpelling=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern bool DeleteObject(nint bitmap);
        internal static BitmapSource Copy()
        {
            // BITMAPINFOHEADER, biPlanes=1, biBitCount=32, BI_RGB.
            uint[] format=[40,3,2,(32u<<16)|1,0,24,0,0,0,0,0];
            nint handle=CreateDIBSection(0,format,0,out nint data,0,0);
            if(handle==0)throw new IOException("cannot create test DIB");
            try
            {
                if(data==0)throw new IOException("missing DIB storage");
                Marshal.Copy(Pixels,0,data,Pixels.Length);
                var copy=ShellThumbnail.CopyBitmap(handle);
                Marshal.Copy(new byte[24],0,data,24);
                return copy;
            }
            finally{if(!DeleteObject(handle))throw new IOException("test bitmap lifetime");}
        }
    }
}

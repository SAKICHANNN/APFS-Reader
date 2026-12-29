using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Core;

// A directory change invalidates the whole mapping, including holes. Do not
// rearm this notification: the view cannot be made consistent by relisting it.
internal sealed class BundleWatch:SafeHandleZeroOrMinusOneIsInvalid
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr FindFirstChangeNotification(string path,bool recurse,uint filter);
    [DllImport("kernel32.dll")]
    static extern bool FindCloseChangeNotification(IntPtr handle);
    [DllImport("kernel32.dll")]
    static extern uint WaitForSingleObject(BundleWatch handle,uint timeout);

    // Path must have a live InputPath or non-redirected pinned directory.
    internal BundleWatch(string path):base(true)
    {
        SetHandle(FindFirstChangeNotification(@"\\?\"+path,false,0x11f)); // no last-access
        if(IsInvalid)throw new IOException("无法监测稀疏包的改动。",new Win32Exception(Marshal.GetLastPInvokeError()));
    }
    internal void Check()
    {
        if(WaitForSingleObject(this,0)!=258)throw new IOException("稀疏包目录已变化或无法监测，已停止读取。");
    }
    protected override bool ReleaseHandle()=>FindCloseChangeNotification(handle);
}

internal readonly record struct BandRow(long Number,LocalStamp Stamp)
{
    internal string Name=>Number.ToString("x",CultureInfo.InvariantCulture);
}

// A completed handle-relative enumeration is a prerequisite for zero filling.
// Directory records are hints for safe opens, never authority to read the file.
// In particular, hard link count and final path are checked on the real handle.
internal sealed class BandIndex
{
    const int Limit=2097152;
    readonly List<BandRow> rows=[];
    internal IReadOnlyList<BandRow> Rows=>rows;
    internal long Covered {get;private set;}
    internal long Used {get;private set;}
    internal bool Lookup(long number,out BandRow row)
    {
        int left=0,right=rows.Count-1;
        while(left<=right)
        {
            int m=left+(right-left)/2;
            long n=rows[m].Number;
            if(n==number){row=rows[m];return true;}
            if(n<number)left=m+1;else right=m-1;
        }
        row=default;return false;
    }
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    static extern bool List(SafeFileHandle h,int kind,[Out]byte[] records,int bytes);

    internal BandIndex(BundleLayout layout,SafeFileHandle directory,ulong volume,CancellationToken token)
    {
        const int prefix=88;
        var buffer=new byte[65536];
        int kind=20; // FileIdExtdDirectoryRestartInfo, then FileIdExtdDirectoryInfo
        int entries=0;
        while(true)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(buffer);
            if(!List(directory,kind,buffer,buffer.Length))
            {
                int error=Marshal.GetLastPInvokeError();
                if(error==18)break; // ERROR_NO_MORE_FILES only
                throw new IOException("未能完整列出稀疏包分片，不能把未列出的内容视为空白。",new Win32Exception(error));
            }
            kind=19;
            ReadOnlySpan<byte> input=buffer;
            while(true)
            {
                if(++entries>Limit+2 || rows.Count>Limit)
                    throw new NotSupportedException("已超出可安全检查的分片文件数上限。");
                if(input.Length<prefix)throw Invalid();
                int next=ReadInt32LittleEndian(input);
                int size=ReadInt32LittleEndian(input[60..]);
                if(size is <2 or >32 || (size&1)!=0 || size>input.Length-prefix ||
                    next!=0 && ((next&7)!=0 || next<prefix+size || next>input.Length-prefix))throw Invalid();
                ReadOnlySpan<char> name=MemoryMarshal.Cast<byte,char>(input.Slice(prefix,size));
                if(name is not ("." or ".."))Add(layout,volume,name,input[..prefix]);
                if(next==0)break;
                input=input[next..];
            }
        }
        if(rows.Count>Limit)throw new NotSupportedException("稀疏包分片文件过多。");
        rows.Sort(static (a,b)=>a.Number.CompareTo(b.Number));
        token.ThrowIfCancellationRequested();
        for(int i=1;i<rows.Count;i++)
            if(rows[i-1].Number==rows[i].Number)throw Invalid();
    }

    void Add(BundleLayout layout,ulong volume,ReadOnlySpan<char> name,ReadOnlySpan<byte> entry)
    {
        long n=0;
        foreach(char ch in name)
        {
            int digit=ch is >= '0' and <= '9'?ch-'0':ch is >= 'a' and <= 'f'?ch-'a'+10:-1;
            if(digit<0 || n>long.MaxValue/16)throw Invalid();
            n=n*16+digit;
        }
        if(n>=layout.Count || name.Length>1 && name[0]=='0')throw Invalid();
        long size=ReadInt64LittleEndian(entry[40..]);
        long width=layout.Width(n);
        uint attrs=ReadUInt32LittleEndian(entry[56..]);
        ulong low=ReadUInt64LittleEndian(entry[72..]),high=ReadUInt64LittleEndian(entry[80..]);
        if((attrs&(WindowsInput.NotLocal|0x10))!=0 || ReadUInt32LittleEndian(entry[68..])!=0 ||
            size<0 || size>width || (low|high)==0)throw Invalid();
        rows.Add(new(n,new(new(volume,low,high,ReadInt64LittleEndian(entry[8..])),size,
            ReadInt64LittleEndian(entry[24..]),ReadInt64LittleEndian(entry[32..]),attrs)));
        if(Covered>layout.Size-width)throw Invalid();
        Covered+=width;
        Used+=size;
    }
    static InvalidDataException Invalid()=>new("分片名称、大小、文件标识或类型异常。拒绝链接、占位文件、子目录和越界分片。");
}

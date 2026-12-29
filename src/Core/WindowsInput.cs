using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
namespace Apfs.Core;

// These values stay in memory. They guard the path-to-handle association between
// a metadata preview and a read. They are neither checksums nor payload evidence.
internal readonly record struct FileKey(ulong Volume,ulong Low,ulong High,long Created);
internal readonly record struct LocalStamp(FileKey Key,long Length,long Write,long Change,uint Attributes);

// Shared Windows read boundary for ordinary images and user-selected copies.
// It exposes no create, write, delete, configuration or raw device operations.
internal static class WindowsInput
{
    internal const int MaxPath=32500;
    internal const uint AttributeAccess=0x80,ReadAccess=0x80000000;
    internal const uint OpenDirectory=0x02200000,OpenFile=0x00200000;
    internal const uint NoRecall=0x00100000;
    internal const uint NotLocal=0x00441440; // offline, recall-on-open/data, device, reparse
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct NameData
    {
        public uint Attributes,CreationLow,CreationHigh,AccessLow,AccessHigh,WriteLow,WriteHigh;
        public uint SizeHigh,SizeLow,Reserved0,Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)]public string Name;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=14)]public string ShortName;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr FindFirstFileEx(string path,int level,out NameData info,int search,IntPtr filter,int flags);
    [DllImport("kernel32.dll")]
    static extern bool FindClose(IntPtr handle);
    [StructLayout(LayoutKind.Sequential)]
    struct IdInfo { public ulong Volume,Low,High; }
    [StructLayout(LayoutKind.Sequential)]
    struct BasicInfo { public long Created,Access,Written,Changed;public uint Attributes; }
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    static extern bool IdInformation(SafeFileHandle h,int kind,out IdInfo id,uint length);
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    static extern bool BasicInformation(SafeFileHandle h,int kind,out BasicInfo info,uint length);

    [StructLayout(LayoutKind.Sequential)]
    struct FileTag { public uint Attributes,Tag; }
    [StructLayout(LayoutKind.Sequential)]
    struct Standard { public long Allocation,End; public uint Links; public byte Pending,IsDirectory; }
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle h,int kind,out FileTag tag,uint length);
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    static extern bool StandardInformation(SafeFileHandle h,int kind,out Standard size,uint length);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFile(string name,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle file,StringBuilder path,uint n,uint flags);

    static string Extended(string path)=>@"\\?\"+path;
    static IOException Error(string reason)
    {
        int e=Marshal.GetLastPInvokeError();
        return new IOException(reason+" "+new Win32Exception(e).Message+"（"+e+"）",unchecked((int)(0x80070000u|(uint)e)));
    }
    static readonly System.Buffers.SearchValues<char> Invalid=System.Buffers.SearchValues.Create(Path.GetInvalidFileNameChars());
    internal static void CheckPart(ReadOnlySpan<char> part)
    {
        if(part.IsEmpty || part is "." or ".." || part.Length>255 ||
            part.ContainsAny(Invalid) || part[^1] is '.' or ' ' || WindowsNames.IsReserved(part))
            throw new IOException("无法安全表示文件名。");
    }
    internal static (ulong Volume,ulong Low,ulong High) Identity(SafeFileHandle h)
    {
        if(!IdInformation(h,18,out var id,24))throw Error("无法确认目录标识。");
        if((id.Low|id.High)==0)throw new IOException("目录缺少可靠的文件标识。");
        return (id.Volume,id.Low,id.High);
    }

    // Executed only after CheckPart. A single literal name, never a wildcard.
    // RECALL_ON_OPEN can be reported by enumeration but not by handle queries.
    internal static bool RequireLocal(string path,bool directory,bool exact,bool allowAbsent=false)
    {
        IntPtr search=FindFirstFileEx(Extended(path),1,out var info,0,IntPtr.Zero,0);
        if(search==new IntPtr(-1))
        {
            // Missing is a first-class outcome, often repeated for every item of a
            // large folder. Never turn access denial or a failing drive into a miss.
            if(allowAbsent && Marshal.GetLastPInvokeError() is 2 or 3)return false;
            throw Error("无法查找本地项目。");
        }
        try
        {
            if((info.Attributes&NotLocal)!=0)
                throw new IOException("拒绝进入链接、挂载点、设备或非本地占位项目。");
            if(((info.Attributes&0x10)!=0)!=directory)
                throw new IOException("本地项目的类型与请求不符。");
            if(exact && !Path.GetFileName(path.AsSpan()).SequenceEqual(info.Name))
                throw new IOException("本地实际名称不同，不使用大小写替代或短名称。");
            return true;
        }
        finally{FindClose(search);}
    }

    internal static LocalStamp Stamp(SafeFileHandle h,bool directory)
    {
        if(!BasicInformation(h,0,out var info,40) || !StandardInformation(h,1,out var size,24) ||
            !IdInformation(h,18,out var id,24) || !GetFileInformationByHandleEx(h,9,out var tag,8))
            throw Error("无法可靠识别本地项目。");
        if((info.Attributes&NotLocal)!=0 || (tag.Attributes&NotLocal)!=0 || tag.Tag!=0 ||
            (size.IsDirectory!=0)!=directory || size.Pending!=0 || (!directory && (size.Links!=1 || size.End<0)) ||
            (id.Low|id.High)==0)
            throw new IOException("本地项目是链接或占位文件，或无法确认其唯一身份。");
        return new(new(id.Volume,id.Low,id.High,info.Created),directory?0:size.End,info.Written,info.Changed,info.Attributes);
    }

    // Call only with already pinned parent components. The caller owns the
    // returned handle. No intermediate hop may be deleted while reaching a child.
    internal static SafeFileHandle? Open(string path,bool directory,bool exact=false,bool probe=false,bool allowAbsent=false,
        bool sequential=false,bool list=false)
    {
        if(path.Length>MaxPath)throw new IOException("本地路径过长。");
        if(path.Length!=3)
        {
            CheckPart(Path.GetFileName(path.AsSpan()));
            if(!RequireLocal(path,directory,exact,allowAbsent))return null;
        }
        if(list && !directory)throw new ArgumentException("仅能列举目录。");
        uint access=directory || probe?AttributeAccess:ReadAccess;
        if(list)access|=1; // FILE_LIST_DIRECTORY
        uint flags=NoRecall|(directory?OpenDirectory:OpenFile|(sequential?0x08000000u:0x10000000u));
        var h=CreateFile(Extended(path),access,directory?3u:1u,IntPtr.Zero,3,flags,IntPtr.Zero);
        try
        {
            if(h.IsInvalid)throw Error("无法以只读方式打开本地项目。");
            if(!GetFileInformationByHandleEx(h,9,out var tag,8))throw Error("无法检查本地项目的类型。");
            if((tag.Attributes&NotLocal)!=0 || tag.Tag!=0 || ((tag.Attributes&0x10)!=0)!=directory)
                throw new IOException("路径包含链接、设备、挂载点或非本地占位项目，已停止读取。");
            var actual=new StringBuilder(path.Length+64);
            uint n=GetFinalPathNameByHandle(h,actual,(uint)actual.Capacity,0);
            if(n==0 || n>=actual.Capacity || !actual.ToString().Equals(Extended(path),StringComparison.OrdinalIgnoreCase))
                throw new IOException("本地实际路径与指定位置不一致。");
            return h;
        }
        catch{h.Dispose();throw;}
    }
}

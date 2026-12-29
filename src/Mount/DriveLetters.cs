using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
namespace Apfs.Mount;

/// Windows checks only, without opening any mounted file system.
public static class DriveLetters
{
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern uint QueryDosDevice(string name,StringBuilder path,int count);
    [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool GetVolumeInformation(string root,StringBuilder volume,int size,out uint serial,out uint maxLen,
        out uint flags,StringBuilder fs,int fsLen);

    public static char Normalize(char ch)
    {
        ch=char.ToUpperInvariant(ch);
        if(ch is <'D' or >'Z')throw new ArgumentException("请选择 D 到 Z 中的空闲盘符。");
        return ch;
    }
    public static bool Free(char ch)
    {
        var path=new StringBuilder(512);
        return QueryDosDevice(Normalize(ch)+":",path,path.Capacity)==0 && Marshal.GetLastWin32Error()==2;
    }
    public static IReadOnlyList<char> Choices()=>"RSTUVWXYZQPONMLKJIHGFED".Where(Free).ToArray();
    public static char Choose()=>Choices().FirstOrDefault() is char c && c!='\0'?c:throw new IOException("没有可用盘符。");
    internal static void CheckWorkspace(char ch,uint expected)
    {
        var name=new StringBuilder(96);var type=new StringBuilder(96);
        if(!GetVolumeInformation(Normalize(ch)+@":\",name,name.Capacity,out var serial,out _,out var flags,type,type.Capacity))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if(serial!=expected || (flags&0xc0000u)!=0 || type.ToString()!="APFS-LOCAL")
            throw new IOException($"Windows 未确认本地工作区（{type}，属性 0x{flags:x}）。已停止挂载。");
    }
    internal static void CheckVolume(char ch,uint expected,bool resourceStreams)
    {
        var name=new StringBuilder(96);var type=new StringBuilder(96);
        if(!GetVolumeInformation(Normalize(ch)+@":\",name,name.Capacity,out var serial,out _,out var flags,type,type.Capacity))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        RequireVolume(serial,expected,type.ToString(),flags,resourceStreams);
    }
    internal static void RequireVolume(uint serial,uint expected,string type,uint flags,bool resourceStreams)
    {
        if(expected==0 || serial!=expected || (flags&0x80000u)==0 || type!="APFS-RO")
            throw new IOException($"Windows 未确认本次只读卷（{type}，属性 0x{flags:x}）。挂载已停止。");
        if(((flags&0x40000u)!=0)!=resourceStreams)
            throw new IOException("Windows 报告的命名流支持与本次挂载设置不符。挂载已停止。");
    }
}

/// The reader (including copy and hash) runs without WinFsp. Only the optional
/// mount path loads the installed, matching WinFsp binaries, from Program Files.
public static class MountRuntime
{
    static readonly string Bin=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"WinFsp","bin");
    static readonly string DotNet=Path.Combine(Bin,"winfsp-msil.dll");
    static readonly string Native=Path.Combine(Bin,"winfsp-x64.dll");
    static readonly object Gate=new();
    static bool loaded;
    // Entry points choose once at startup. A drive captures its label at
    // construction. The setting does not change any on-disk volume name.
    internal static bool EnglishLabels {get;private set;}
    public static void UseEnglishLabels(bool enabled)=>EnglishLabels=enabled;
    public static string? Version
    {
        get
        {
            if(!Environment.Is64BitProcess || RuntimeInformation.ProcessArchitecture!=Architecture.X64 ||
                !File.Exists(DotNet) || !File.Exists(Native))return null;
            return FileVersionInfo.GetVersionInfo(DotNet).FileVersion;
        }
    }
    internal static void Prepare()
    {
        lock(Gate)
        {
            if(loaded)return;
            if(Version==null)throw new NotSupportedException("挂载需要 WinFsp x64 和配套的 .NET 组件。仍可浏览和校验复制。");
            var asm=AssemblyName.GetAssemblyName(DotNet);
            if(asm.Name!="winfsp-msil" || asm.Version?.Major!=2)
                throw new NotSupportedException("需要兼容的 WinFsp 2.x 组件。");
            _=NativeLibrary.Load(Native);
            var installed=AssemblyLoadContext.Default.LoadFromAssemblyPath(DotNet);
            if(!string.Equals(installed.Location,DotNet,StringComparison.OrdinalIgnoreCase))
                throw new IOException("WinFsp 托管组件的加载位置不符。");
            loaded=true;
        }
    }
}

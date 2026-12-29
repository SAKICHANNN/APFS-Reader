using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Apfs.Device;
namespace Apfs.Export;

/// Pins each directory component while it is in use. No input filename ever
/// reaches the native layer until it is a single Windows-safe component.
internal sealed partial class OutputDirectory:IDisposable
{
    internal const int MaxPathChars=Apfs.Core.WindowsInput.MaxPath;
    readonly List<(string path,SafeFileHandle handle)> chain=[];
    readonly HashSet<string> ours=new(StringComparer.Ordinal);
    readonly string root;
    public string Job {get;private set;}="";
    public string Files {get;private set;}="";
    string Extras=>Path.Combine(Job,"附加数据");
    public string Current=>chain[^1].path;
    public long Free {get;}
    public uint Serial {get;private set;}
    public string FileSystem {get;private set;}="";
    internal static string Extended(string name)=>@"\\?\"+name;
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFile(string name,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool CreateDirectory(string name,IntPtr security);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool GetVolumeInformationByHandleW(SafeFileHandle file,IntPtr label,uint labelSize,out uint serial,
        out uint componentLength,out uint flags,StringBuilder fs,uint fsLength);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool GetVolumeNameForVolumeMountPoint(string path,StringBuilder buffer,uint length);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool DeviceIoControl(SafeFileHandle device,uint code,IntPtr a,uint n,byte[] data,uint length,out uint used,IntPtr overlapped);
    internal static Exception Error(string desc)
    {
        int e=Marshal.GetLastWin32Error();
        return new IOException(desc+" "+new Win32Exception(e).Message+"（"+e+"）",unchecked((int)(0x80070000u|(uint)e)));
    }

    public OutputDirectory(string destination,CancellationToken cancel=default,int? sourceDisk=null)
        :this(destination,false,cancel,sourceDisk){}
    readonly bool readOnly;
    OutputDirectory(string destination,bool readOnly,CancellationToken cancel,int? sourceDisk,bool compareLocal=false)
    {
        this.readOnly=readOnly;
        this.compareLocal=compareLocal;
        if(!Path.IsPathFullyQualified(destination) || destination.StartsWith(@"\\",StringComparison.Ordinal) ||
           destination.Length<3 || !char.IsAsciiLetter(destination[0]) || destination[1]!=':' ||
           destination.AsSpan(2).Contains(':'))
            throw new IOException("请选择本机磁盘上的普通文件夹。");
        string folder=Path.TrimEndingDirectorySeparator(Apfs.Core.WindowsNames.FullLocalPath(destination));
        root=Path.GetPathRoot(folder)??throw new IOException("目标磁盘无效。");
        var drive=new DriveInfo(root);
        if(drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("校验复制仅支持本地磁盘。");
        try
        {
            Pin(root);
            var fs=new StringBuilder(64);
            if(!GetVolumeInformationByHandleW(chain[0].handle,IntPtr.Zero,0,out uint serial,out uint max,out uint flags,fs,64))
                throw Error("无法确认目标文件系统。");
            Serial=serial;FileSystem=fs.ToString();
            if(max<240 || FileSystem is not ("NTFS" or "ReFS" or "exFAT"))
                throw new IOException("请选择本地 NTFS、ReFS 或 exFAT 卷上的文件夹。");
            if(compareLocal && sourceDisk is int disk && PhysicalDisks(root).Contains(disk))
                throw new IOException("本地副本与 APFS 分区位于同一物理盘。请选择独立副本。");
            if(!readOnly)
            {
                if((flags&0x80000)!=0)throw new IOException("目标是只读卷，不能写入副本。");
                var disks=PhysicalDisks(root);
                if(sourceDisk.HasValue && disks.Contains(sourceDisk.Value) || Discovery.Scan(cancel).Any(d=>disks.Contains(d.DiskNumber)))
                    throw new IOException("目标位于含 APFS 分区的物理盘上。请选择其他磁盘。");
            }
            foreach(string part in folder[root.Length..].Split('\\',StringSplitOptions.RemoveEmptyEntries))
            {
                cancel.ThrowIfCancellationRequested();
                CheckPart(part);
                if(!readOnly && part.EndsWith(".sparsebundle",StringComparison.OrdinalIgnoreCase))
                    throw new IOException("为保护分片镜像，不能在稀疏包内创建文件。请选择包外的独立位置。");
                Pin(Path.Combine(Current,part));
            }
            if(readOnly)Job=Current;
            else Free=drive.AvailableFreeSpace;
        }
        catch{Dispose();throw;}
    }
    static HashSet<int> PhysicalDisks(string root)
    {
        var guid=new StringBuilder(128);
        if(!GetVolumeNameForVolumeMountPoint(root,guid,128))throw Error("无法确认目标卷身份。");
        using var device=CreateFile(guid.ToString().TrimEnd('\\'),0,3,IntPtr.Zero,3,0,IntPtr.Zero);
        if(device.IsInvalid)throw Error("无法确认目标物理盘。");
        var bytes=new byte[8192];
        if(!DeviceIoControl(device,0x00560000,IntPtr.Zero,0,bytes,(uint)bytes.Length,out uint n,IntPtr.Zero))
            throw Error("无法读取目标物理盘布局。");
        int count=BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if(count is <1 or >340 || n<8+count*24)throw new IOException("目标磁盘范围异常。");
        var disks=new HashSet<int>();
        for(int i=0;i<count;i++)
        {
            int index=BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8+24*i));
            if(index<0)throw new IOException("目标盘号无效。");
            disks.Add(index);
        }
        return disks;
    }
    internal static void CheckPart(string part)=>Apfs.Core.WindowsInput.CheckPart(part);
    void Pin(string path)
    {
        if(path.Length>MaxPathChars)throw new IOException("目标路径过长。");
        var h=Apfs.Core.WindowsInput.Open(path,true,exact:compareLocal && Job.Length!=0)!;
        try
        {
            if(chain.Count>0)
            {
                var fs=new StringBuilder(64);
                if(!GetVolumeInformationByHandleW(h,IntPtr.Zero,0,out var id,out _,out _,fs,64) || id!=Serial)
                    throw new IOException("目标卷在复制过程中发生变化。");
            }
            chain.Add((path,h));
        }
        catch{h.Dispose();throw;}
    }
    void Add(string name)
    {
        if(readOnly)throw new InvalidOperationException();
        CheckPart(name);
        string dir=Path.Combine(Current,name);
        if(!ours.Contains(dir))
        {
            if(!CreateDirectory(Extended(dir),IntPtr.Zero))throw Error("不能创建新目录，已有内容会保留。");
            ours.Add(dir);
        }
        Pin(dir);
    }
    public void Begin(int relativeLength=0,bool isolated=false)
    {
        if(Job.Length!=0)throw new InvalidOperationException();
        var prefix=isolated?"APFS-独立核对":"APFS";
        var name=FormattableString.Invariant($"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}");
        if(Path.Combine(Current,name).Length+1L+Math.Max(relativeLength,"核对记录.jsonl".Length)>MaxPathChars)
            throw new IOException("目标文件夹路径过长，无法保存全部文件。请改用更靠近盘符的文件夹。");
        Add(name);
        Job=Current;
        Add("文件");
        Files=Current;
    }
    public void Enter(string relative,bool extra=false)
    {
        if(Files.Length==0)throw new InvalidOperationException();
        var pieces=relative.TrimStart('\\').Split('\\',StringSplitOptions.RemoveEmptyEntries);
        foreach(string p in pieces)CheckPart(p);
        string target=pieces.Aggregate(extra?Extras:Files,Path.Combine);
        while(Current.Length>Job.Length && !(target.Equals(Current,StringComparison.Ordinal) ||
            target.StartsWith(Current+"\\",StringComparison.Ordinal)))Pop();
        if(Current==target)return;
        foreach(string p in target[(Current.Length+1)..].Split('\\'))Add(p);
    }
    public OutputFile Create(string filename)
    {
        CheckPart(filename);
        if(Files.Length==0 || !(Current.Equals(Files,StringComparison.Ordinal) || Current.StartsWith(Files+"\\",StringComparison.Ordinal) ||
           Current.StartsWith(Extras+"\\",StringComparison.Ordinal)))throw new InvalidOperationException();
        var target=Path.Combine(Current,filename);
        if(target.Length>MaxPathChars)throw new IOException("目标文件名过长。");
        return new OutputFile(target);
    }
    internal OutputFile NewReport(out string path,bool directoryIndex=false)
    {
        if(readOnly || Job.Length!=0)throw new InvalidOperationException();
        var name=directoryIndex?
            FormattableString.Invariant($"APFS-目录-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..12]}.apfsindex"):
            FormattableString.Invariant($"APFS-核对-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..12]}.jsonl");
        path=Path.Combine(Current,name);
        if(path.Length>MaxPathChars || Current.Length+1+OutputFile.TemporaryNameLength>MaxPathChars)
            throw new IOException("报告保存路径过长，请改用更靠近盘符的文件夹。");
        return new OutputFile(path);
    }
    public FileStream Journal()
    {
        if(readOnly || Job.Length==0)throw new InvalidOperationException();
        return new FileStream(Path.Combine(Job,"核对记录.jsonl"),FileMode.CreateNew,FileAccess.Write,FileShare.Read);
    }
    void Pop(){chain[^1].handle.Dispose();chain.RemoveAt(chain.Count-1);}
    public void Dispose(){while(chain.Count>0)Pop();}
}

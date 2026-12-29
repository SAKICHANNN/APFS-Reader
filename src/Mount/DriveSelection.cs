using Apfs.Core;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Apfs.Mount;

public sealed partial class DriveMount
{
    [StructLayout(LayoutKind.Sequential)]
    struct HandleInfo
    {
        public FileAttributes Attributes;
        public uint CreatedLo,CreatedHi,AccessLo,AccessHi,WriteLo,WriteHi,Serial,SizeHi,SizeLo,Links,IdHi,IdLo;
        public readonly ulong Id=>((ulong)IdHi<<32)|IdLo;
        public readonly ulong Size=>((ulong)SizeHi<<32)|SizeLo;
    }
    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Unicode,SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern SafeFileHandle CreateFileW(string path,uint access,FileShare share,nint security,uint disposition,
        uint flags,nint template);
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle,out HandleInfo info);

    internal static void RequireSelection(Catalog tree,Entry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if(entry.Parent==null || entry.Path.Length+2>=260 || (!entry.IsFolder && !entry.Readable) ||
            !ReferenceEquals(tree.Find(entry.Path),entry))
            throw new IOException("仅可定位本次挂载目录中的普通文件或文件夹。");
        for(var part=entry;part.Parent!=null;part=part.Parent)
        {
            string name=part.Name;
            int clsid=name.LastIndexOf(".{",StringComparison.Ordinal);
            if(part.ObjectId==0 || part.Renamed || part.Problem!=null || part.IdentityNotice!=null ||
                (!ReferenceEquals(part,entry) && !part.IsFolder) ||
                (clsid>=0 && Guid.TryParseExact(name.AsSpan(clsid+1),"B",out _)) ||
                name.Length is 0 or >255 || name[^1] is ' ' or '.' || WindowsNames.Reserved(name) ||
                WindowsNames.HasDisplayControl(name) || name.Any(c=>"\"*:<>?\\/|".Contains(c)) ||
                Path.GetExtension(name).ToUpperInvariant() is ".LNK" or ".URL" or ".WEBSITE" or ".PIF" or ".SCF"
                    or ".LIBRARY-MS" or ".SEARCH-MS" or ".SEARCHCONNECTOR-MS" or ".APPREF-MS")
                throw new IOException("路径包含已转换、待核对或无效的名称，无法定位。");
        }
    }

    // ReadOnlyFileSystem publishes the APFS object ID as the WinFsp IndexNumber.
    // This comparison is scoped to a single mount, never to another filesystem.
    internal static void RequireSelectionInfo(Entry entry,uint expectedSerial,uint observedSerial,ulong id,
        FileAttributes attributes,ulong length)
    {
        const FileAttributes unsafeFlags=FileAttributes.ReparsePoint|FileAttributes.Offline|FileAttributes.Device;
        if(observedSerial!=expectedSerial || id!=entry.ObjectId ||
            (attributes&(FileAttributes.ReadOnly|unsafeFlags))!=FileAttributes.ReadOnly ||
            attributes.HasFlag(FileAttributes.Directory)!=entry.IsFolder ||
            (!entry.IsFolder && length!=(ulong)entry.Length))
            throw new IOException("Windows 返回的卷、文件标识、属性或大小与所选项目不符，已停止定位。");
    }

    /// <summary>
    /// Check the current mount while a selected file is open and return
    /// its session serial. A folder's containing drive has a different
    /// serial. Never wait for host teardown while a file handle is held.
    /// </summary>
    public uint VerifySelectionVolume(CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        if(catalog.Faulted)throw new IOException("来源已断开，无法定位。");
        VerifyIdentity(()=>
        {
            if(!UsesFolder && new DriveInfo(Root).DriveType!=DriveType.Fixed)throw new IOException("无法确认本次挂载的本地盘符。");
            cancel.ThrowIfCancellationRequested();
            CheckVolume();
        });
        cancel.ThrowIfCancellationRequested();
        return serial;
    }

    internal void ConfirmSelection(Entry entry,uint observedSerial,ulong id,FileAttributes attributes,ulong length)
        =>VerifyIdentity(()=>RequireSelectionInfo(entry,serial,observedSerial,id,attributes,length));

    internal void ConfirmSelectionReady(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        // Contention with another check is not evidence of an identity failure.
        if(!Monitor.TryEnter(gate))throw new IOException("挂载正在核实或卸载，请稍后再试。");
        try{ObjectDisposedException.ThrowIf(!Ready,this);}
        finally{Monitor.Exit(gate);}
        cancel.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// 在后台核实当前只读挂载的目录项。返回的句柄只请求属性访问，由调用者释放。
    /// 持有句柄不能阻止断线或盘符重用。交给资源管理器前仍须复查当前挂载。
    /// </summary>
    public IDisposable PinSelection(Entry entry,CancellationToken cancel=default)=>OpenSelection(entry,false,cancel);

    /// <summary>
    /// 打开已核对挂载序号、对象编号与长度的单个普通文件。调用者持有并释放返回的只读句柄。
    /// </summary>
    public SafeFileHandle OpenSelectedFile(Entry entry,CancellationToken cancel=default)=>OpenSelection(entry,true,cancel);

    internal string SelectionPath(Entry entry,bool data)
    {
        RequireSelection(catalog,entry);
        if(data && entry.IsFolder)throw new IOException("只能读取普通文件。");
        string path=MountPoint+entry.Path;
        if(!data && path.Length>=260)throw new IOException("The path is too long to select in Explorer.");
        return path;
    }

    SafeFileHandle OpenSelection(Entry entry,bool data,CancellationToken cancel)
    {
        const uint ReadAttributes=0x80,OpenExisting=3,BackupSemantics=0x02000000,OpenReparsePoint=0x00200000;
        cancel.ThrowIfCancellationRequested();
        string path=SelectionPath(entry,data);
        VerifySelectionVolume(cancel);
        const uint GenericRead=0x80000000,OpenNoRecall=0x00100000;
        var handle=data?
            CreateFileW(@"\\?\"+path,GenericRead,FileShare.Read,0,OpenExisting,OpenReparsePoint|OpenNoRecall,0):
            CreateFileW(path,ReadAttributes,FileShare.Read|FileShare.Write|FileShare.Delete,
                0,OpenExisting,BackupSemantics|OpenReparsePoint,0);
        try
        {
            if(handle.IsInvalid)throw new IOException("无法在盘符中核实所选项目。",new Win32Exception(Marshal.GetLastPInvokeError()));
            cancel.ThrowIfCancellationRequested();
            if(!GetFileInformationByHandle(handle,out var info))
                throw new IOException("Windows 未能返回所选项目的标识。",new Win32Exception(Marshal.GetLastPInvokeError()));
            ConfirmSelection(entry,info.Serial,info.Id,info.Attributes,info.Size);
            VerifySelectionVolume(cancel);
            ConfirmSelectionReady(cancel);
            return handle;
        }
        catch{handle.Dispose();throw;}
    }
}

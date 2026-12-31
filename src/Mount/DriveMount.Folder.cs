using Apfs.Core;
using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Apfs.Mount;

// Only Reader can provide the pinned parent. Mount owns the reservation
// until its WinFsp host has finished stopping, including a teardown retry.
internal interface IMountFolder:IDisposable
{
    string MountPoint {get;}
    void CheckParent();
    void RequireVacant();
}

public sealed partial class DriveMount
{
    readonly IMountFolder? folder;
    FolderIdentity? identity;
    bool released;

    internal DriveMount(Catalog catalog,Func<IMountFolder> reserve,bool resourceStreams,IDisposable? attached=null,
        MountRole role=MountRole.Single)
        :this(catalog,role,resourceStreams)
    {
        folder=reserve()??throw new IOException("The temporary folder could not be reserved.");
        if(attached!=null)Own(attached);
    }

    internal static DriveMount StartFolder(Catalog catalog,Func<IMountFolder> reserve,bool allowUncertain=false,
        bool resourceStreams=false,MountRole role=MountRole.Single)
    {
        VerifySource(catalog,allowUncertain);
        return new DriveMount(catalog,reserve,resourceStreams,role:role).StartChecked();
    }

    void ReleaseFolder()
    {
        if(released || folder==null)return;
        folder.Dispose();
        released=true;
    }

    void CheckVolume()
    {
        if(folder==null)
        {
            DriveLetters.CheckVolume(Letter,serial,ResourceStreams);
            return;
        }
        folder.CheckParent();
        var observed=InspectFolder(folder.MountPoint,serial,catalog.Root,ResourceStreams,identity);
        folder.CheckParent();
        // Initialized inside Connect, before any consumer sees the mount.
        identity??=observed;
    }

    internal readonly record struct FolderIdentity(uint ParentVolume,ulong Junction,Guid Target);

    // Accept the specific pair of NT volume names that WinFsp writes
    // for its local disk mounts. Do not follow a symbolic link, a UNC
    // destination, a subdirectory or a drive letter through this path.
    internal static Guid FolderTarget(ReadOnlySpan<byte> value)
    {
        const string prefix=@"\Device\Volume";
        int length=(prefix.Length+38+1)*2,stride=length+2;
        const uint mountPoint=0xa0000003;
        if(value.Length!=16+2*stride || BinaryPrimitives.ReadUInt32LittleEndian(value)!=mountPoint ||
            BinaryPrimitives.ReadUInt16LittleEndian(value[4..])!=value.Length-8 ||
            BinaryPrimitives.ReadUInt16LittleEndian(value[6..])!=0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(value[8..])!=0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(value[10..])!=length ||
            BinaryPrimitives.ReadUInt16LittleEndian(value[12..])!=stride ||
            BinaryPrimitives.ReadUInt16LittleEndian(value[14..])!=length ||
            !value.Slice(16,stride).SequenceEqual(value[(16+stride)..]) ||
            BinaryPrimitives.ReadUInt16LittleEndian(value[(16+length)..])!=0)
            throw new IOException("This folder is not the expected temporary volume.");
        var target=MemoryMarshal.Cast<byte,char>(value.Slice(16,length));
        if(!target.StartsWith(prefix,StringComparison.Ordinal) || target[^1]!='\\' ||
            !Guid.TryParseExact(target.Slice(prefix.Length,38),"B",out var id) || id==Guid.Empty ||
            !target.Slice(prefix.Length,38).Equals(id.ToString("B"),StringComparison.OrdinalIgnoreCase))
            throw new IOException("The temporary folder target is invalid.");
        return id;
    }

    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool DeviceIoControl(SafeFileHandle handle,uint control,nint input,int inputSize,
        [Out] byte[] output,int capacity,out int transferred,nint overlapped);

    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true,CharSet=CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle,StringBuilder name,int size,
        out uint serial,out uint component,out uint flags,StringBuilder type,int typeSize);

    static SafeFileHandle OpenFolderHandle(string path,bool point)
    {
        const uint attributes=0x80,open=3,backup=0x02000000,noRecall=0x00100000,reparse=0x00200000;
        var handle=CreateFileW(path,attributes,FileShare.Read|FileShare.Write|FileShare.Delete,
            0,open,backup|noRecall|(point?reparse:0),0);
        if(!handle.IsInvalid)return handle;
        int error=Marshal.GetLastPInvokeError();
        handle.Dispose();
        throw new IOException("Could not open the temporary volume.",new Win32Exception(error));
    }

    static FolderIdentity Junction(SafeFileHandle handle)
    {
        const FileAttributes required=FileAttributes.ReparsePoint|FileAttributes.Directory;
        const uint getReparsePoint=0x900a8;
        if(!GetFileInformationByHandle(handle,out var info) || info.Id==0 ||
            (info.Attributes&(required|FileAttributes.Offline|FileAttributes.Device))!=required)
            throw new IOException("The temporary folder is missing or has changed.");
        byte[] data=new byte[16*1024];
        if(!DeviceIoControl(handle,getReparsePoint,0,0,data,data.Length,out int count,0) || (uint)count>data.Length)
            throw new IOException("Could not verify the temporary folder target.");
        return new(info.Serial,info.Id,FolderTarget(data.AsSpan(0,count)));
    }

    // Open a read-only root handle for a local workspace in a new mount
    // directory. Callers can use this handle for relative opens without
    // following the same path a second time. Never accept an NTFS fallback.
    internal static SafeFileHandle OpenWorkspaceFolder(IMountFolder location,uint serial,ulong rootId,ushort limit)
    {
        if(serial==0 || rootId==0 || limit==0)throw new ArgumentException("Missing volume identity.");
        location.CheckParent();
        using var point=OpenFolderHandle(location.MountPoint,true);
        var identity=Junction(point);
        var folder=OpenFolderHandle(location.MountPoint,false);
        try
        {
            var label=new StringBuilder(128);
            var type=new StringBuilder(64);
            const FileAttributes invalid=FileAttributes.Device|FileAttributes.Offline|FileAttributes.ReparsePoint;
            if(!GetVolumeInformationByHandleW(folder,label,label.Capacity,out var actual,out var component,
                out var flags,type,type.Capacity) || actual!=serial || component!=limit || (flags&0xc0000u)!=0 ||
                type.ToString()!="APFS-LOCAL" || !GetFileInformationByHandle(folder,out var info) ||
                info.Serial!=serial || info.Id!=rootId ||
                (info.Attributes&(invalid|FileAttributes.Directory))!=FileAttributes.Directory)
                throw new IOException("The editable workspace root did not match the selected volume.");
            using var current=OpenFolderHandle(location.MountPoint,true);
            if(identity!=Junction(point) || identity!=Junction(current))
                throw new IOException("The temporary workspace folder changed.");
            location.CheckParent();
            return folder;
        }
        catch{folder.Dispose();throw;}
    }

    internal static FolderIdentity InspectFolder(string path,uint expected,Entry root,bool streams,
        FolderIdentity? previous=null)
    {
        using var point=OpenFolderHandle(path,true);
        var identity=Junction(point);
        if(previous.HasValue && previous.Value!=identity)
            throw new IOException("The temporary mount point has changed.");

        // Follow only this checked junction to query its root, then verify
        // both the still-open junction and the current directory entry.
        using var folder=OpenFolderHandle(path,false);
        var name=new StringBuilder(96);
        var type=new StringBuilder(96);
        if(!GetVolumeInformationByHandleW(folder,name,name.Capacity,out var number,out _,out var flags,type,type.Capacity))
            throw new IOException("Could not verify the mounted volume.",new Win32Exception(Marshal.GetLastPInvokeError()));
        DriveLetters.RequireVolume(number,expected,type.ToString(),flags,streams);
        if(!GetFileInformationByHandle(folder,out var info))
            throw new IOException("Could not verify the mounted root.",new Win32Exception(Marshal.GetLastPInvokeError()));
        RequireSelectionInfo(root,expected,info.Serial,info.Id,info.Attributes,info.Size);
        using var current=OpenFolderHandle(path,true);
        if(identity!=Junction(point) || identity!=Junction(current))
            throw new IOException("The temporary mount changed during verification.");
        return identity;
    }
}

using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Apfs.Core;
using Fsp;
using Info=Fsp.Interop.FileInfo;
using Vol=Fsp.Interop.VolumeInfo;
namespace Apfs.Mount;

internal static class MountLabel
{
    internal static string Format(string prefix,string name)
    {
        var value=new StringBuilder(prefix+" · ");
        foreach(char c in name.Normalize())
        {
            if(value.Length>=30)break;
            value.Append(char.IsControl(c) || "\\/:*?\"<>|".Contains(c) ||
                c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'?'_':c);
        }
        if(char.IsHighSurrogate(value[^1]))value.Length--;
        return value.ToString();
    }
}

internal sealed partial class ReadOnlyFileSystem:FileSystemBase
{
    readonly Catalog catalog;
    readonly string label;
    readonly uint serial;
    readonly byte[] dirAcl,fileAcl;
    readonly MountCounters counters;
    readonly bool resourceStreams;
    readonly TailBudget tails=new();
    const uint MutationMask=0x500D0156U; // generic all/write, owners, DELETE, ACL, EA, attributes, data
    const uint ReadData=0x80000001U;
    const uint DeleteOnClose=0x1000U;
    const uint Execute=0x20U;
    const uint AttrReadOnly=1U,AttrDirectory=0x10U,AttrOffline=0x1000U;

    public ReadOnlyFileSystem(Catalog catalog,uint serial,MountCounters counters,MountRole role,bool resourceStreams=false)
    {
        this.catalog=catalog;this.serial=serial;this.counters=counters;
        this.resourceStreams=resourceStreams;
        using var identity=WindowsIdentity.GetCurrent();
        string sid=identity.User?.Value??throw new UnauthorizedAccessException("无法确认当前用户。");
        dirAcl=Acl(sid,"FRFX");
        fileAcl=Acl(sid,"FR");
        string prefix=role switch
        {
            MountRole.Current=>"当前",MountRole.Reference=>"对照",MountRole.Single=>"",
            _=>throw new ArgumentException("不支持的挂载角色。")
        };
        string mode=catalog.Snapshot!=null?(catalog.Historical?"旧快照":"快照"):catalog.Historical?"旧版":catalog.Partial?"部分":"只读";
        if(role!=MountRole.Single)prefix+=mode+" "+(catalog.Snapshot?.Xid??catalog.Space?.Checkpoint??catalog.Volume.Xid);
        else prefix=mode;
        label=MountLabel.Format(prefix,catalog.Volume.Name);
    }
    static byte[] Acl(string sid,string rights)
    {
        var sd=new RawSecurityDescriptor($"O:{sid}G:{sid}D:P(A;;{rights};;;{sid})");
        var data=new byte[sd.BinaryLength];sd.GetBinaryForm(data,0);
        return data;
    }

    // WinFsp 2.2 defines VolumeParams.ReadOnlyVolume but omits a public host
    // property. Require the exact managed flag and refuse unrecognized layouts.
    // Windows must independently report FILE_READ_ONLY_VOLUME after mounting.
    static void RequireReadOnlyFlag(FileSystemHost host)
    {
        const BindingFlags Fields=BindingFlags.Public|BindingFlags.NonPublic;
        var p=typeof(FileSystemHost).GetField("_VolumeParams",Fields|BindingFlags.Instance);
        var fs=p?.FieldType.GetField("Flags",Fields|BindingFlags.Instance);
        var ro=p?.FieldType.GetField("ReadOnlyVolume",Fields|BindingFlags.Static);
        if(p==null || fs?.FieldType!=typeof(uint) || ro?.IsLiteral!=true || ro.GetRawConstantValue() is not uint mask ||
           mask!=0x200u || p.GetValue(host) is not object value || fs.GetValue(value) is not uint flags)
            throw new NotSupportedException("此版本的 WinFsp 缺少可核实的只读标记。");
        fs.SetValue(value,flags|mask);
        p.SetValue(host,value);
        if(fs.GetValue(p.GetValue(host)) is not uint check || (check&mask)==0)
            throw new NotSupportedException("WinFsp 只读标记未生效。");
    }
    public override int Init(object state)
    {
        var h=(FileSystemHost)state;
        h.SectorSize=512;
        h.SectorsPerAllocationUnit=(ushort)(catalog.BlockSize/512);
        h.MaxComponentLength=255;
        h.FileSystemName="APFS-RO";
        h.VolumeSerialNumber=serial;
        h.VolumeCreationTime=Time(catalog.Root.CreatedUtc);
        h.FileInfoTimeout=1000;h.VolumeInfoTimeout=1000;h.DirInfoTimeout=1000;h.SecurityTimeout=1000;
        h.CasePreservedNames=true;
        h.UnicodeOnDisk=true;
        h.PersistentAcls=true;
        h.NamedStreams=resourceStreams;
        h.PostDispositionWhenNecessaryOnly=true;
        h.RejectIrpPriorToTransact0=true;
        RequireReadOnlyFlag(h);
        return STATUS_SUCCESS;
    }
    public override int ExceptionHandler(Exception ex)
    {
        counters.Fail("挂载请求失败。"+ex.Message);
        return STATUS_IO_DEVICE_ERROR;
    }
    // Windows periodically asks for permissions on the drive root and
    // missing system files. These probes must not wake up a resting disk.
    // Only actual entries, directory listings and data reads require I/O.
    bool Current()
    {
        if(catalog.Faulted)return false;
        try{catalog.Verify(false);return true;}
        catch(Exception)when(catalog.Faulted){return false;}
    }
    public override void DispatcherStopped(bool normally)
    {
        if(!normally)counters.Interrupted();
    }
    public override void Unmounted(object state)=>counters.Unmounted();
    public override int GetVolumeInfo(out Vol info)
    {
        info=default;info.TotalSize=(ulong)catalog.Capacity;
        // Capacity accounting is informational. The read-only flag, ACLs
        // and mutation denials apply even when Explorer shows free blocks.
        info.FreeSize=(ulong)(catalog.ExplorerFreeBytes??0);
        info.SetVolumeLabel(label);
        return catalog.Faulted?STATUS_DEVICE_NOT_CONNECTED:STATUS_SUCCESS;
    }
    static ulong Time(DateTime? t)
    {
        if(t==null || t.Value.Year<1601)return 0;
        return (ulong)t.Value.ToFileTimeUtc();
    }
    static uint Attribute(Entry e)=>AttrReadOnly|(e.IsFolder?AttrDirectory:e.Readable?0U:AttrOffline);
    Info Describe(Entry e,MacAttribute? fork=null)
    {
        ulong size=e.IsFolder?0:(ulong)Math.Max(0,fork?.Length??e.Length);
        ulong block=(ulong)catalog.BlockSize;
        return new Info
        {
            FileAttributes=Attribute(e),AllocationSize=(size+block-1)/block*block,FileSize=size,
            CreationTime=Time(e.CreatedUtc),LastWriteTime=Time(e.ModifiedUtc),
            ChangeTime=Time(e.ChangedUtc),LastAccessTime=Time(e.AccessedUtc),
            // Reserved by WinFsp 2.2. Expose each path with the same file ID.
            // The APFS and observed link counts live in the reader itself.
            IndexNumber=e.ObjectId,HardLinks=0
        };
    }
    public override int GetSecurityByName(string path,out uint attrs,ref byte[] descriptor)
    {
        attrs=0;
        if(catalog.Faulted)return STATUS_DEVICE_NOT_CONNECTED;
        // No requested access mask here. An attribute probe is not a data request.
        var entry=Resolve(path,out _,out _);
        if(entry==null)return STATUS_OBJECT_NAME_NOT_FOUND;
        if(entry.Parent!=null && !Current())return STATUS_DEVICE_NOT_CONNECTED;
        attrs=Attribute(entry);
        if(descriptor!=null)descriptor=entry.IsFolder?dirAcl:fileAcl;
        return STATUS_SUCCESS;
    }
    public override int GetSecurity(object node,object desc,ref byte[] descriptor)
    {
        descriptor=((Entry)node).IsFolder?dirAcl:fileAcl;
        return STATUS_SUCCESS;
    }
    sealed class ReadHandle(MacAttribute? fork,DecodedTail? tail,bool counted)
    {
        internal readonly MacAttribute? Fork=fork;
        internal readonly DecodedTail? Tail=tail;
        internal int Counted=counted?1:0;
    }
    public override int Open(string name,uint options,uint access,out object node,out object desc,out Info info,out string normalized)
    {
        node=desc=null!;info=default;normalized=null!;
        if(catalog.Faulted)return STATUS_DEVICE_NOT_CONNECTED;
        if((access&MutationMask)!=0 || (options&DeleteOnClose)!=0)return STATUS_MEDIA_WRITE_PROTECTED;
        bool data=(access&ReadData)!=0;
        var e=Resolve(name,out var fork,out bool blockedFork);
        if(e==null)
        {
            if(blockedFork && data && (access&Execute)==0 && (options&1)==0)
                counters.DenyData(MountDataDenial.ResourceOpen);
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }
        if(e.Parent!=null && !Current())return STATUS_DEVICE_NOT_CONNECTED;
        if(e.IsFolder && (options&64)!=0)return STATUS_FILE_IS_A_DIRECTORY;
        if(!e.IsFolder && (options&1)!=0)return STATUS_NOT_A_DIRECTORY;
        if(!e.IsFolder && (access&Execute)!=0)return STATUS_ACCESS_DENIED;
        // FILE_LIST_DIRECTORY and FILE_READ_DATA share a bit.
        if(!e.IsFolder && !e.Readable && data)
        {
            counters.DenyData(MountDataDenial.FileOpen);
            return STATUS_FILE_CORRUPT_ERROR;
        }
        node=e;info=Describe(e,fork);normalized=e.Path;
        if(e.Readable && (data || fork!=null || e.UsesCompression))
        {
            if(fork!=null)normalized+=":"+ResourceStream;
            // A cached decoded tail must never bypass validation of a
            // separate decmpfs header, even on a tiny sequential read.
            var tail=e.UsesCompression && !e.HasExternalCompressionHeader?new DecodedTail(catalog,e,tails,counters):null;
            var handle=new ReadHandle(fork,tail,data);
            if(data && !counters.TryOpen())
            {
                tail?.Dispose();
                node=null!;info=default;normalized=null!;
                return STATUS_DEVICE_NOT_CONNECTED;
            }
            desc=handle;
        }
        return STATUS_SUCCESS;
    }
    // Cleanup 对应本次打开的最后一个 Windows 句柄。直到 Close 仍可能有缓存读取，
    // 因此这里仅停止计数，压缩尾段和资源分支描述继续有效。
    void ReleaseHandle(object desc)
    {
        if(desc is ReadHandle handle && Interlocked.Exchange(ref handle.Counted,0)!=0)counters.Cleanup();
    }
    public override void Cleanup(object node,object desc,string name,uint flags)=>ReleaseHandle(desc);
    public override void Close(object node,object desc)
    {
        ReleaseHandle(desc);
        (desc as ReadHandle)?.Tail?.Dispose();
    }
    public override int GetFileInfo(object node,object desc,out Info info)
    {
        info=Describe((Entry)node,(desc as ReadHandle)?.Fork);
        return catalog.Faulted || ((Entry)node).Parent!=null && !Current()?STATUS_DEVICE_NOT_CONNECTED:STATUS_SUCCESS;
    }
    public override int Read(object node,object desc,IntPtr buffer,ulong offset,uint length,out uint transferred)
    {
        transferred=0;
        var e=(Entry)node;
        if(catalog.Faulted)return STATUS_DEVICE_NOT_CONNECTED;
        if(e.IsFolder)return STATUS_FILE_IS_A_DIRECTORY;
        var handle=desc as ReadHandle;
        var fork=handle?.Fork;
        if(!e.Readable || fork is {Readable:false})
        {
            if(length!=0)counters.DenyData(fork==null?MountDataDenial.FileRead:MountDataDenial.ResourceRead);
            return STATUS_FILE_CORRUPT_ERROR;
        }
        if(length==0)return STATUS_SUCCESS;
        ulong size=(ulong)(fork?.Length??e.Length);
        if(offset>=size)return STATUS_END_OF_FILE;
        if(buffer==IntPtr.Zero || length>int.MaxValue)return STATUS_INVALID_PARAMETER;
        int remaining=(int)Math.Min(length,size-offset);
        var scratch=ArrayPool<byte>.Shared.Rent(Math.Min(1024*1024,remaining));
        if(!counters.TryBeginRead())
        {
            ArrayPool<byte>.Shared.Return(scratch);
            return STATUS_DEVICE_NOT_CONNECTED;
        }
        try
        {
            while(remaining>0)
            {
                int part=Math.Min(remaining,scratch.Length);
                long pos=checked((long)offset+transferred);
                if(handle?.Tail is DecodedTail tail)tail.Read(e,pos,scratch.AsSpan(0,part));
                else catalog.Read(e,pos,scratch.AsSpan(0,part),fork);
                Marshal.Copy(scratch,0,IntPtr.Add(buffer,(int)transferred),part);
                remaining-=part;
                transferred+=(uint)part;
            }
            // The last copy to the caller follows the catalog's own read check.
            if(catalog.Faulted)
            {
                transferred=0;
                counters.Fail(catalog.Failure??"卷在读取时已断开。");
                return STATUS_DEVICE_NOT_CONNECTED;
            }
            counters.Add(transferred);
            return STATUS_SUCCESS;
        }
        catch(Exception ex)
        {
            transferred=0;counters.Fail(ex.Message);
            return catalog.Faulted?STATUS_DEVICE_NOT_CONNECTED:STATUS_DATA_ERROR;
        }
        finally
        {
            counters.EndRead();
            ArrayPool<byte>.Shared.Return(scratch,true);
        }
    }
    public override int ReadDirectory(object node,object desc,string pattern,string marker,IntPtr buffer,uint length,out uint count)
    {
        count=0;
        if(!Current())return STATUS_DEVICE_NOT_CONNECTED;
        if(!((Entry)node).IsFolder)return STATUS_NOT_A_DIRECTORY;
        int status=SeekableReadDirectory(node,desc,pattern,marker,buffer,length,out count);
        // Recheck the in-memory interruption latch once per page. A false
        // ReadDirectoryEntry result would instead publish a partial page as EOF.
        if(!catalog.Faulted)return status;
        count=0;
        return STATUS_DEVICE_NOT_CONNECTED;
    }
    // This context belongs to one seekable page, never to the directory or handle.
    // A new page resumes from the last emitted name, even if a record did not fit.
    sealed class DirectoryCursor {internal int Next;}

    public override bool ReadDirectoryEntry(object node,object desc,string pattern,string marker,ref object context,
        out string name,out Info info)
    {
        var dir=(Entry)node;
        var cursor=context as DirectoryCursor;
        int pos=cursor?.Next??(context is int at?at:marker switch
        {
            null or ""=>dir.Parent==null?0:-2,
            "."=>dir.Parent==null?0:-1,
            ".."=>0,
            _=>dir.After(marker)
        });
        if(pos>=dir.Children.Count) {name=null!;info=default;return false;}
        if(cursor==null)context=cursor=new DirectoryCursor();
        cursor.Next=pos+1;
        var e=pos switch {-2=>dir,-1=>dir.Parent!,_=>dir.Children[pos]};
        name=pos switch {-2=>".",-1=>"..",_=>e.Name};
        info=Describe(e);return true;
    }
    public override int GetDirInfoByName(object node,object desc,string fileName,out string normalized,out Info info)
    {
        normalized=null!;info=default;
        if(catalog.Faulted)return STATUS_DEVICE_NOT_CONNECTED;
        var dir=(Entry)node;
        if(!dir.IsFolder)return STATUS_NOT_A_DIRECTORY;
        Entry? e=fileName switch {"."=>dir,".."=>dir.Parent,_=>dir.Child(fileName)};
        if(e==null)return STATUS_OBJECT_NAME_NOT_FOUND;
        if(e.Parent!=null && !Current())return STATUS_DEVICE_NOT_CONNECTED;
        normalized=fileName is "." or ".."?fileName:e.Name;
        info=Describe(e);return STATUS_SUCCESS;
    }
}

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Apfs.Device;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Reader;

internal sealed partial class WorkspaceFileGuard
{
    readonly DestinationProof? destination;
    SafeFileHandle? destinationVolume;

    // The caller must keep the read-only source pinned and revalidate its unique
    // live selection on demand. A disk number from an earlier scan is insufficient.
    internal sealed class SourceExclusion(Target selected,Func<IReadOnlyList<Target>> inventory)
    {
        internal Target Verify()
        {
            ArgumentNullException.ThrowIfNull(inventory);
            PhysicalSourceBinding.VerifyTarget(selected,inventory());
            return selected;
        }
    }

    internal static WorkspaceFileGuard OpenAwayFrom(string path,bool create,SourceExclusion source)=>
        new(path,create,exclude:source??throw new ArgumentNullException(nameof(source)));

    internal static WorkspaceFileGuard StageImageAwayFrom(string target,long bytes,SourceExclusion source)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        return new(target,true,bytes,exclude:source??throw new ArgumentNullException(nameof(source)));
    }

    internal static WorkspaceFileGuard StageRecoveryAwayFrom(string target,long bytes,SourceExclusion source)
    {
        if(bytes<3*4096 || bytes%4096!=0)throw new InvalidDataException("恢复副本必须包含完整的提交页。");
        return new(target,true,bytes,recovery:true,exclude:source??throw new ArgumentNullException(nameof(source)));
    }

    internal readonly record struct Mapping(ulong Serial,int Disk,int Partition,Guid PartitionId,
        int Bus,long Start,long Length,int Sector);

    internal sealed class DestinationProof
    {
        readonly SourceExclusion source;
        readonly Func<Mapping> read;
        readonly Mapping initial;

        internal DestinationProof(SourceExclusion source,Func<Mapping> read)
        {
            this.source=source;
            this.read=read;
            initial=Check();
        }

        Mapping Check()
        {
            var selected=source.Verify();
            var current=read();
            if(current.Disk==selected.DiskNumber || current.PartitionId==selected.PartitionId)
                throw new IOException("工作区目标与源分区位于同一物理盘或具有重复分区标识。请选择独立磁盘。");
            return current;
        }

        // Source selection was proven on both sides of opening the pinned
        // handle. For live journal I/O compare its mapping to that same
        // independent destination without running WMI inside a callback.
        internal void VerifyPinned()
        {
            if(read()!=initial)throw new IOException("本地工作区的目标卷映射已变化。");
        }

        internal void Verify()
        {
            if(Check()!=initial)throw new IOException("工作区目标物理盘或分区映射已变化。");
        }
    }

    internal void VerifyPinnedDestination()=>
        (destination??throw new IOException("缺少独立工作区目标证明。")).VerifyPinned();

    internal static T AtWriteBoundary<T>(DestinationProof? proof,Func<T> action)
    {
        proof?.Verify();
        return action();
    }

    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Unicode,SetLastError=true)]
    static extern SafeFileHandle CreateFileW(string name,uint access,uint share,nint security,uint disposition,uint flags,nint template);
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    static extern bool DeviceIoControl(SafeFileHandle device,uint code,byte[]? input,uint length,
        [Out] byte[] data,uint size,out uint used,nint overlapped);

    DestinationProof PinDestination(SourceExclusion source,string parent,ulong volume)=>
        PinDestination(source,parent,volume,parents,out destinationVolume);

    static DestinationProof PinDestination(SourceExclusion source,string parent,ulong volume,
        List<SafeFileHandle> parents,out SafeFileHandle? destinationVolume)
    {
        // PinParents already validated this exact volume GUID root and NTFS ancestry.
        // Never resolve the drive letter again or construct a physical-drive path.
        string root=parent[..49];
        var rootKey=Confirm(parents[0],root,true,volume).Key;
        var parentKey=Confirm(parents[^1],parent,true,volume).Key;
        var device=destinationVolume=CreateFileW(root[..^1],0,3,0,3,0,0);
        if(device.IsInvalid)throw Error("无法固定工作区所在卷。");
        byte[] Query(uint code,byte[]? input,int capacity)
        {
            byte[] output=new byte[capacity];
            // A metadata-only open of the volume can be served below
            // NTFS. Query NTFS through the already pinned volume root.
            var channel=code==0x90064?parents[0]:device;
            if(!DeviceIoControl(channel,code,input,(uint)(input?.Length??0),output,(uint)capacity,out uint used,0))
                throw Error($"无法确认工作区卷的物理映射（{code:X}）。");
            if(used>capacity)throw new IOException("目标卷返回了异常长度。");
            return output[..(int)used];
        }
        string DeviceName()
        {
            var name=new StringBuilder(1024);
            uint used=GetFinalPathNameByHandleW(parents[0],name,(uint)name.Capacity,2); // VOLUME_NAME_NT
            if(used==0 || used>=name.Capacity)throw Error("无法确认工作区卷根的设备名称。");
            return MatchDeviceRoot(name.ToString(),Query(0x004d0008,null,2048)); // IOCTL_MOUNTDEV_QUERY_DEVICE_NAME
        }
        string pinned=DeviceName();
        return new(source,()=>
        {
            if(DeviceName()!=pinned)throw new IOException("目标设备名称已变化。");
            var mapping=ReadMapping(volume,Query);
            if(DeviceName()!=pinned)throw new IOException("查询过程中目标设备名称已变化。");
            if(Confirm(parents[0],root,true,volume).Key!=rootKey || Confirm(parents[^1],parent,true,volume).Key!=parentKey)
                throw new IOException("工作区卷根或目标目录身份已变化。");
            return mapping;
        });
    }

    internal static string MatchDeviceRoot(string root,ReadOnlySpan<byte> reply)
    {
        // MOUNTDEV_NAME has a byte count followed by UTF-16, without a NUL.
        // Volume names are transient corroboration within this lease only.
        const string prefix=@"\Device\HarddiskVolume";
        if(reply.Length<4 || reply.Length>2048 || reply.Length%2!=0 ||
            BinaryPrimitives.ReadUInt16LittleEndian(reply)!=reply.Length-2)
            throw new IOException("工作区卷设备名称的长度不符。");
        var name=MemoryMarshal.Cast<byte,char>(reply[2..]);
        if(!name.StartsWith(prefix,StringComparison.Ordinal) || name.Length<=prefix.Length ||
            name[prefix.Length..].ContainsAnyExceptInRange('0','9') ||
            root.Length!=name.Length+1 || root[^1]!='\\' || !name.SequenceEqual(root.AsSpan(0,name.Length)))
            throw new IOException("工作区卷根和物理映射不属于同一个设备。");
        return name.ToString();
    }

    // Narrow Windows x64 allowlist. Require a complete basic GPT partition on
    // direct ATA/SATA/NVMe storage. Do not infer backing disks for VHD, Spaces,
    // RAID, multipath or opaque controllers. Unsupported queries have no fallback.
    internal static Mapping ReadMapping(ulong volume,Func<uint,byte[]?,int,byte[]> query)
    {
        static int I(byte[] data,int at)=>BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));
        static long L(byte[] data,int at)=>BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(at));
        static void Need(bool ok)
        {
            if(!ok)throw new IOException("无法证明目标是单个独立物理盘上的普通 NTFS 分区。");
        }
        byte[] ntfs=query(0x90064,null,96); // FSCTL_GET_NTFS_VOLUME_DATA
        Need(volume!=0 && ntfs.Length==96 && BinaryPrimitives.ReadUInt64LittleEndian(ntfs)==volume);
        int sector=I(ntfs,40);
        Need(sector is 512 or 4096);
        byte[] device=query(0x2d1400,new byte[12],4096); // StorageDeviceProperty, PropertyStandardQuery
        Need(device.Length is >=40 and <=4096 && I(device,0)>=40 && I(device,0)<=device.Length &&
            I(device,4)==device.Length && device[8]==0 && device[9]==0 && device[10]==0 &&
            I(device,32)>=0 && I(device,32)<=device.Length-36);
        int bus=I(device,28);
        Need(bus is 3 or 11 or 17);
        byte[] number=query(0x2d1080,null,12); // IOCTL_STORAGE_GET_DEVICE_NUMBER
        Need(number.Length==12 && I(number,0)==7);
        int disk=I(number,4),partition=I(number,8);
        Need(disk is >=0 and <=65535 && partition is >=1 and <=16384);
        byte[] part=query(0x70048,null,144); // IOCTL_DISK_GET_PARTITION_INFO_EX
        Need(part.Length==144 && I(part,0)==1 && I(part,24)==partition &&
            new Guid(part.AsSpan(32,16))==new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"));
        Guid id=new(part.AsSpan(48,16));
        long start=L(part,8),length=L(part,16);
        Need(id!=Guid.Empty && start>=sector*2 && start%sector==0 && length>0 && length%sector==0 &&
            length<=long.MaxValue-start && L(ntfs,8)>0 && L(ntfs,8)<=length/sector);

        byte[] ranges=query(0x560000,null,8192); // IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS
        Need(ranges.Length>=8);
        int count=I(ranges,0);
        Need(count is >=1 and <=340 && ranges.Length==8+24*count);
        long next=start;
        for(int i=0;i<count;i++)
        {
            int at=8+i*24;
            long size=L(ranges,at+16);
            Need(I(ranges,at)==disk && L(ranges,at+8)==next && size>0 && size%sector==0 && size<=start+length-next);
            next+=size;
        }
        Need(next==start+length);
        return new(volume,disk,partition,id,bus,start,length,sector);
    }
}

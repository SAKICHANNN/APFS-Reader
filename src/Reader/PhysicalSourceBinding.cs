using System.Buffers.Binary;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Device;

namespace Apfs.Reader;

// A metadata binding, not a claim about file contents. A verified slice must
// also bind its own content proof before any workspace log can be reused.
// Keep the live Target (including its process-local token) out of persistence.
internal sealed class PhysicalSourceBinding
{
    internal Target Selected {get;}
    internal long Length=>Selected.Size;
    internal Guid ContainerId {get;}
    internal ulong CheckpointXid {get;}
    internal Guid VolumeId {get;}
    internal ulong VolumeXid {get;}
    internal string Fingerprint {get;}

    static IReadOnlyList<Target> Complete(DiscoveryReport report)
    {
        if(report==null || report.Skipped.Count!=0)
            throw new IOException("APFS 分区清单不完整，无法排除重复的来源身份。");
        return report.Targets;
    }

    // Shared with the destination guard. Never silently follow a disk number
    // change on a live channel, even if the GPT identity appears unchanged.
    internal static void VerifyTarget(Target selected,IReadOnlyList<Target> present)
    {
        ArgumentNullException.ThrowIfNull(selected);
        selected.Validate();
        if(string.IsNullOrWhiteSpace(selected.Model) || selected.Bus is not ("USB" or "SATA" or "NVMe" or "SD") ||
            selected.HardwareToken is not {Length:64} token || !token.All(char.IsAsciiHexDigit) ||
            present==null || present.Any(t=>t==null))
            throw new IOException("无法确认源分区的物理盘、硬件身份或当前连接。");
        // A single formerly selected device that reappears under a new
        // number also fails the live binding. That need not mean two copies.
        if(!present.Any(t=>t.DiskNumber==selected.DiskNumber) &&
            present.Count(t=>t.PartitionId==selected.PartitionId)==1 &&
            present.Any(t=>(selected with{DiskNumber=t.DiskNumber}).Matches(t)))
            throw new IOException("连接期间磁盘编号已变化。请关闭本次会话，重新识别设备后再打开工作区。");
        Discovery.ValidateSelection(selected,present);
        var numbers=new HashSet<int>();
        var ids=new HashSet<Guid>();
        long end=0;
        foreach(var t in present.OrderBy(t=>t.Offset))
        {
            t.Validate();
            if(t.DiskNumber!=selected.DiskNumber)
            {
                if(t.HardwareToken==token)throw new IOException("多个盘号对应同一源盘硬件身份。");
                continue;
            }
            if(t.DiskId!=selected.DiskId || t.HardwareToken!=token || t.Bus!=selected.Bus ||
                t.DiskSize!=selected.DiskSize || t.Sector!=selected.Sector || t.Model!=selected.Model ||
                !numbers.Add(t.PartitionNumber) || !ids.Add(t.PartitionId) || t.Offset<end)
                throw new IOException("源盘身份、分区编号或范围存在冲突。");
            end=checked(t.Offset+t.Size);
        }
    }

    internal WorkspaceFileGuard.SourceExclusion Exclude(Func<DiscoveryReport> inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        return new(Selected,()=>Complete(inventory()));
    }

    // The supplied reader starts at partition byte zero. Only the GPT target
    // carries the offset in the containing disk. Parse the actual supplied bytes
    // instead of accepting free-standing container, checkpoint or volume records.
    internal static PhysicalSourceBinding Capture(Target selected,DiscoveryReport inventory,ISource partition,
        Guid volumeId,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        VerifyTarget(selected,Complete(inventory));
        ArgumentNullException.ThrowIfNull(partition);
        void CheckReader()
        {
            cancel.ThrowIfCancellationRequested();
            if(partition.Length!=selected.Size || partition is ISourceInterruption {InterruptionReason:not null} ||
                partition is PartitionSource live &&
                (live.Disconnected || !selected.Matches(live.Device)))
                throw new IOException("分区读通道的身份或长度不符。");
        }
        CheckReader();
        if(volumeId==Guid.Empty)throw new InvalidDataException("缺少指定卷的 UUID。");
        var box=new Container(partition,cancel);
        if(!box.Log.IsEmpty || box.BlockSize%selected.Sector!=0 || box.Capacity%box.BlockSize!=0)
            throw new InvalidDataException("容器布局或检查点不完整。");
        var selection=box.Inspect(box.Latest,cancel);
        var volumes=selection.Volumes;
        if(selection.Historical || !selection.Log.IsEmpty ||
            !box.Latest.VolumeIds.SequenceEqual(volumes.Select(v=>v.Id)) ||
            volumes.DistinctBy(v=>v.Uuid).Count()!=volumes.Count ||
            volumes.SingleOrDefault(v=>v.Uuid==volumeId) is not {Unsupported:null} volume ||
            volume.ObjectMap>=box.Capacity/box.BlockSize)
            throw new InvalidDataException("当前检查点缺少可唯一识别、可读取的指定卷。");
        byte[] header=new byte[box.BlockSize];
        partition.Read(checked(volume.Block*box.BlockSize),header);
        Blocks.Verify(header,13,box.Latest.Xid,volume.Id);
        if(VolumeHeader.Parse(header,volume.Block)!=volume)
            throw new InvalidDataException("绑定时卷头发生变化。");
        box.VerifyStable(cancel);
        CheckReader();
        return new(selected,box,volume,header);
    }

    PhysicalSourceBinding(Target target,Container box,VolumeHeader volume,byte[] header)
    {
        Selected=target;
        ContainerId=box.Uuid;
        CheckpointXid=box.Latest.Xid;
        VolumeId=volume.Uuid;
        VolumeXid=volume.Xid;
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Number(ulong value)
        {
            Span<byte> bytes=stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes,value);
            hash.AppendData(bytes);
        }
        // Fixed-width fields, GUIDs in network order. No localized names, drive
        // letters, volatile disk numbers, hardware tokens or process secrets.
        hash.AppendData("APFS-PHYSICAL-SOURCE-1\0"u8);
        hash.AppendData(target.DiskId.ToByteArray(true));
        Number((ulong)target.DiskSize);Number((ulong)target.Sector);
        hash.AppendData(target.PartitionId.ToByteArray(true));
        Number((ulong)target.PartitionNumber);Number((ulong)target.Offset);Number((ulong)Length);
        hash.AppendData(ContainerId.ToByteArray(true));
        Number((ulong)box.BlockSize);Number((ulong)box.Capacity);
        Number(CheckpointXid);Number((ulong)box.Latest.Block);Number((ulong)box.Latest.ObjectMap);
        hash.AppendData(Convert.FromHexString(box.CheckpointIdentity));
        hash.AppendData(VolumeId.ToByteArray(true));
        Number(volume.Id);Number(VolumeXid);Number((ulong)volume.Block);
        hash.AppendData(header);
        Fingerprint=Convert.ToHexString(hash.GetHashAndReset());
    }

    internal void Revalidate(DiscoveryReport inventory,ISource partition,CancellationToken cancel=default)
    {
        if(Capture(Selected,inventory,partition,VolumeId,cancel).Fingerprint!=Fingerprint)
            throw new IOException("分区映射、容器检查点或卷事务已变化，拒绝复用工作区。");
    }

    // Only after closing the old channel and independently opening a new one.
    // A new process must capture anew: the hardware token cannot cross processes.
    internal PhysicalSourceBinding Reconnect(Target current,DiscoveryReport inventory,ISource partition,
        CancellationToken cancel=default)
    {
        ArgumentNullException.ThrowIfNull(current);
        if(!(Selected with{DiskNumber=current.DiskNumber}).Matches(current))
            throw new IOException("重接设备的硬件身份或分区映射与原来源不符。");
        var next=Capture(current,inventory,partition,VolumeId,cancel);
        if(next.Fingerprint!=Fingerprint)throw new IOException("重接后的来源版本与工作区不符。");
        return next;
    }
}

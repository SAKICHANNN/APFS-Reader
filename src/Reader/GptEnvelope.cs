using System.Security.Cryptography;
using System.Text;
using Apfs.Core;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader;

/// <summary>
/// A single-partition GPT disk created in a new ordinary file. The caller can
/// choose sector size but cannot choose device addresses or writable extents.
/// </summary>
public sealed record NativeDiskLayout(int SectorBytes,long PartitionBytes,Guid DiskId,Guid PartitionId)
{
    internal const int Padding=1<<20;
    public long DiskBytes=>checked(PartitionBytes+2L*Padding);
    public long PartitionStart=>Padding;

    internal static bool Supported(long bytes)=>bytes>0 && (bytes&((1L<<20)-1))==0 &&
        (bytes>>20)<=int.MaxValue && NativeVolumes.DiskSizesMiB.Contains((int)(bytes>>20));
    // Editing an existing volume does not run the blank image formatter.
    // The APFS writer still verifies the complete volume at its exact size.
    internal static bool SparseCopy(long bytes)=>ExistingVolume.RevisionSize(bytes) &&
        (!Supported(bytes) || ChunkActiveImage.Supports(bytes));
    internal bool Valid=>CopyValid && Supported(PartitionBytes);
    internal bool CopyValid=>SectorBytes is 512 or 4096 && ExistingVolume.RevisionSize(PartitionBytes) &&
        DiskId!=Guid.Empty && PartitionId!=Guid.Empty && DiskId!=PartitionId &&
        DiskId!=Partition.ApfsType && PartitionId!=Partition.ApfsType;

    internal void CheckCopy()
    {
        if(!CopyValid)throw new ArgumentException("Unsupported APFS partition size, identifiers or sector size.");
    }

    internal NativeDiskLayout ForCopy()
    {
        CheckCopy();
        return new(SectorBytes,PartitionBytes,Guid.NewGuid(),Guid.NewGuid());
    }

    internal void Check()
    {
        if(!Valid)throw new ArgumentException("请选择 512 或 4096 字节扇区，以及支持的 GPT 镜像容量。");
    }

    internal static NativeDiskLayout New(int sector,long bytes)
    {
        var plan=new NativeDiskLayout(sector,bytes,Guid.NewGuid(),Guid.NewGuid());
        plan.Check();
        return plan;
    }
}

// UEFI 2.11 §5.2–5.3. Both headers and arrays, protective MBR and
// *all* bytes outside the partition are immutable throughout a session.
internal sealed class GptEnvelope
{
    const int Pad=NativeDiskLayout.Padding,EntryBytes=128,Entries=128,Table=Entries*EntryBytes;
    readonly byte[] front=new byte[Pad],back=new byte[Pad];
    readonly NativeDiskLayout plan;
    internal NativeDiskLayout Layout=>plan;
    internal ReadOnlySpan<byte> Leading=>front;
    internal ReadOnlySpan<byte> Trailing=>back;
    internal GptEnvelope(NativeDiskLayout plan)
    {
        plan.CheckCopy();
        this.plan=plan;
        int sector=plan.SectorBytes;
        long end=plan.DiskBytes/sector-1,first=Pad/sector;
        int tables=Table/sector;
        var mbr=front.AsSpan();
        mbr[448]=2; // first CHS 0,0,2
        mbr[450]=0xee;
        // Conventional 255 heads and 63 sectors per track for legacy readers.
        long cylinder=end/(255*63);
        if(cylinder>1023)mbr.Slice(451,3).Fill(0xff);
        else
        {
            mbr[451]=(byte)(end/63%255);
            mbr[452]=(byte)((end%63+1)|((cylinder>>2)&0xc0));
            mbr[453]=(byte)(cylinder&255);
        }
        WriteUInt32LittleEndian(mbr[454..],1);
        WriteUInt32LittleEndian(mbr[458..],checked((uint)Math.Min(end,uint.MaxValue)));
        mbr[510]=0x55;mbr[511]=0xaa;
        var entries=front.AsSpan(2*sector,Table);
        Partition.ApfsType.TryWriteBytes(entries);
        plan.PartitionId.TryWriteBytes(entries[16..]);
        WriteInt64LittleEndian(entries[32..],first);
        WriteInt64LittleEndian(entries[40..],first+plan.PartitionBytes/sector-1);
        Encoding.Unicode.GetBytes("APFS",entries[56..128]);
        uint crc=Bytes.Crc32(entries);
        entries.CopyTo(back.AsSpan(Pad-sector-Table,Table));

        void Header(Span<byte> h,long self,long other,long table)
        {
            "EFI PART"u8.CopyTo(h);
            WriteUInt32LittleEndian(h[8..],0x00010000);
            WriteUInt32LittleEndian(h[12..],92);
            WriteInt64LittleEndian(h[24..],self);
            WriteInt64LittleEndian(h[32..],other);
            WriteInt64LittleEndian(h[40..],2+tables);
            WriteInt64LittleEndian(h[48..],end-tables-1);
            plan.DiskId.TryWriteBytes(h[56..]);
            WriteInt64LittleEndian(h[72..],table);
            WriteUInt32LittleEndian(h[80..],Entries);
            WriteUInt32LittleEndian(h[84..],EntryBytes);
            WriteUInt32LittleEndian(h[88..],crc);
            WriteUInt32LittleEndian(h[16..],Bytes.Crc32(h[..92]));
        }
        Header(front.AsSpan(sector,sector),1,end,2);
        Header(back.AsSpan(Pad-sector),end,1,end-tables);
    }

    // The general reader lists APFS partitions only. Seeing one entry
    // there does not exclude unrelated partitions or nonstandard boot
    // data. Match the complete envelope before admitting a private edit.
    internal static (NativeDiskLayout Layout,Partition Partition,GptEnvelope Envelope) Inspect(ISource disk)
    {
        if(disk.Length<2L*Pad || !ExistingVolume.RevisionSize(disk.Length-2L*Pad))
            throw new NotSupportedException("Unsupported GPT image size.");
        if(DiskLayout.Read(disk) is not [var part] || part.SectorSize is not (512 or 4096) ||
            part.Start!=Pad || part.Length!=disk.Length-2L*Pad)
            throw Invalid();
        Span<byte> id=stackalloc byte[16];
        disk.Read(part.SectorSize+56,id);
        var layout=new NativeDiskLayout(part.SectorSize,part.Length,new(id),part.Id);
        if(!layout.CopyValid)throw Invalid();
        var envelope=new GptEnvelope(layout);
        envelope.Verify(disk);
        return (layout,part,envelope);
    }

    // The only caller supplies the new, exclusive, already pinned stage.
    internal void Initialize(WorkspaceFileGuard stage)
    {
        var file=stage.Stream;
        stage.BeginDisk(plan);
        file.Write(Leading);
        file.Position=plan.DiskBytes-Pad;
        file.Write(Trailing);
        file.Flush(true);
        stage.VerifyStage();
        Verify(new Readback(file));
        file.Position=Pad;
    }

    static InvalidDataException Invalid()=>new("GPT 表或分区外字节与创建计划不一致，不能发布磁盘镜像。");

    sealed class Readback(FileStream file):ISource
    {
        public long Length=>file.Length;
        public void Read(long offset,Span<byte> destination)
        {
            Bounds.Require(Length,offset,destination.Length);
            file.Position=offset;
            file.ReadExactly(destination);
        }
        public void Dispose(){}
    }

    internal void Verify(FileStream file)=>Verify(new Readback(file));

    internal void Verify(ISource disk)
    {
        if(disk.Length!=plan.DiskBytes ||
            DiskLayout.Read(disk,plan.SectorBytes) is not [var partition] ||
            partition!=new Partition(Pad,plan.PartitionBytes,plan.PartitionId,"APFS",plan.SectorBytes))
            throw Invalid();
        Span<byte> buffer=stackalloc byte[8192];
        for(int i=0;i<Pad;i+=buffer.Length)
        {
            disk.Read(i,buffer);
            if(!buffer.SequenceEqual(front.AsSpan(i,buffer.Length)))throw Invalid();
            disk.Read(plan.DiskBytes-Pad+i,buffer);
            if(!buffer.SequenceEqual(back.AsSpan(i,buffer.Length)))throw Invalid();
        }
    }

    internal string Digest(FileStream file,string partitionSha256,CancellationToken cancel,
        Action<long,long>? progress=null)
    {
        Verify(file);
        using var whole=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var part=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf=new byte[Pad];
        file.Position=0;
        void Report(long at)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Invoke(at,plan.DiskBytes);
            cancel.ThrowIfCancellationRequested();
            if(file.Position!=at || file.Length!=plan.DiskBytes)throw Invalid();
        }
        try
        {
            Report(0);
            long trailer=plan.DiskBytes-Pad;
            for(long pos=0;pos<plan.DiskBytes;)
            {
                cancel.ThrowIfCancellationRequested();
                // Never mix even one sector of the backup GPT into the
                // partition digest when its size is not a whole MiB.
                int count=pos==trailer?Pad:(int)Math.Min(Pad,trailer-pos);
                var bytes=buf.AsSpan(0,count);
                file.ReadExactly(bytes);
                if(pos==0 || pos==trailer)
                {
                    if(!bytes.SequenceEqual(pos==0?front:back))throw Invalid();
                }
                else part.AppendData(bytes);
                whole.AppendData(bytes);
                pos+=count;
                if(pos<plan.DiskBytes && pos%(16*Pad)==0)Report(pos);
            }
            if(file.Position!=plan.DiskBytes || file.Length!=plan.DiskBytes ||
                Convert.ToHexString(part.GetHashAndReset())!=partitionSha256)throw Invalid();
            string digest=Convert.ToHexString(whole.GetHashAndReset());
            Report(plan.DiskBytes);
            return digest;
        }
        finally{Array.Clear(buf);}
    }
}

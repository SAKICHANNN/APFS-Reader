using System.Buffers.Binary;
namespace Apfs.Core;

// Apple sparseimage v3. A continuation follows all physical slots of its
// predecessor. Its sequence starts at zero. See apfs-fuse DeviceSparseImage.cpp
// and fstool block/sparse/image.rs for the two different big-endian layouts.
internal sealed class SparseFileIndex
{
    const int HeaderSize=4096,First=64,Next=56;
    const int FirstSlots=(HeaderSize-First)/4,NextSlots=(HeaderSize-Next)/4;
    // Enough for a full 32-bit sector count with 1 MiB bands. At the cap,
    // sorted keys/ordinals cost 16 MiB and original headers just over 8 MiB.
    const int MaxMappings=2*1024*1024;
    // A one-based logical band number in the high half, and its physical
    // ordinal in the low half. This lets the runtime sort primitive integers.
    readonly ulong[] locations;
    readonly byte[][] tables;
    readonly long band;
    internal SparseDetails Details {get;}

    static uint U(ReadOnlySpan<byte> b,int at)=>BinaryPrimitives.ReadUInt32BigEndian(b[at..]);
    static ulong Q(ReadOnlySpan<byte> b,int at)=>BinaryPrimitives.ReadUInt64BigEndian(b[at..]);
    long TableAt(int i)=>i==0?0:checked(HeaderSize+FirstSlots*band+(i-1)*(HeaderSize+NextSlots*band));
    long BandAt(int ordinal)
    {
        int precedingHeaders=ordinal<FirstSlots?1:2+(ordinal-FirstSlots)/NextSlots;
        return checked(ordinal*band+precedingHeaders*HeaderSize);
    }

    internal SparseFileIndex(ISource file,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(file.Length<HeaderSize || file.Length%512!=0)throw new InvalidDataException("稀疏镜像的文件头或末尾不完整。");
        byte[] header=new byte[HeaderSize];
        file.Read(0,header);
        cancel.ThrowIfCancellationRequested();
        if(!header.AsSpan(0,4).SequenceEqual("sprs"u8) || U(header,4)!=3 || U(header,12)!=1 ||
           header.AsSpan(36,28).ContainsAnyExcept((byte)0))
            throw new NotSupportedException("仅支持已知的第 3 版稀疏镜像。文件头的版本、标志或保留字段无法识别。");
        uint sectors=U(header,16),per=U(header,8);
        if(U(header,28)!=0)throw new NotSupportedException("稀疏镜像的逻辑扇区数超出当前支持的 32 位范围。");
        if(sectors==0 || per==0 || U(header,32)!=sectors)
            throw new InvalidDataException("稀疏镜像的扇区数记录不一致或无效。");
        long size=sectors*512L;
        band=per*512L;
        long count=1+(size-1)/band;
        var (tableCount,capacity)=Layout(file.Length,Q(header,20),count);
        tables=new byte[tableCount][];
        tables[0]=header;
        locations=new ulong[capacity];
        int used=0,ordinal=0;
        long assigned=0;
        for(int i=0;i<tableCount;i++)
        {
            cancel.ThrowIfCancellationRequested();
            if(i!=0)
            {
                header=tables[i]=new byte[HeaderSize];
                file.Read(TableAt(i),header);
                cancel.ThrowIfCancellationRequested();
                if(!header.AsSpan(0,4).SequenceEqual("sprs"u8) || U(header,4)!=i-1 || U(header,8)!=1 ||
                    header.AsSpan(20,36).ContainsAnyExcept((byte)0))
                    throw new NotSupportedException("稀疏镜像的扩展表标识、编号、标志或保留字段无法识别。");
                ulong expected=i+1<tableCount?(ulong)TableAt(i+1):0;
                if(Q(header,12)!=expected)throw new InvalidDataException("稀疏镜像的扩展表位置或结束标记不正确。");
            }
            for(int entry=i==0?First:Next;entry<HeaderSize;entry+=4,ordinal++)
            {
                uint number=U(header,entry);
                // Keep existing single-table support for unused interior slots.
                // In a chain accept only a full physical prefix and zero suffix.
                if(tableCount>1 && (number!=0)!=(ordinal<capacity))
                    throw new InvalidDataException("稀疏镜像的多表分片不连续，或末表与文件长度不一致。");
                if(number==0)continue;
                if(number>count)throw new InvalidDataException("稀疏镜像的逻辑分片编号超出范围。");
                long amount=Math.Min(band,size-band*(number-1L));
                if(BandAt(ordinal)>file.Length-amount)
                    throw new InvalidDataException("稀疏镜像已有映射指向文件末尾之外，不能按空白读取。");
                assigned+=amount;
                locations[used++]=((ulong)number<<32)|(uint)ordinal;
            }
        }
        // Sorting bounds the cost of adversarial key distributions, without
        // allocating for unassigned logical bands. Check clashes across tables.
        cancel.ThrowIfCancellationRequested();
        Array.Sort(locations,0,used);
        cancel.ThrowIfCancellationRequested();
        for(int i=1;i<used;i++)
            if((locations[i-1]>>32)==(locations[i]>>32))throw new InvalidDataException("稀疏镜像的逻辑分片编号重复。");
        Details=new("SPARSEIMAGE v3",file.Length,size,band,count,used,size-assigned,0,false,false);
    }

    (int Tables,int Capacity) Layout(long length,ulong next,long logicalBands)
    {
        long end=TableAt(1);
        if(next==0)
        {
            if(length>end)throw new NotSupportedException("稀疏镜像包含单表范围以外的内容。");
            return (1,FirstSlots);
        }
        // Compute every allowed header offset from the physical layout. Never
        // seek to an unchecked link or trust the chain to terminate on its own.
        if(next!=(ulong)end || length<=end)throw new InvalidDataException("稀疏镜像的首个扩展表位置不正确。");
        long remaining=length-end,stride=HeaderSize+NextSlots*band;
        long full=(remaining-1)/stride,tail=remaining-full*stride-HeaderSize;
        if(tail<band || tail%band!=0)
            throw new InvalidDataException("稀疏镜像的扩展表或末尾分片不完整。");
        long allocated=FirstSlots+full*NextSlots+tail/band;
        if(allocated>logicalBands)throw new InvalidDataException("稀疏镜像分配的分片数超过逻辑容量。");
        if(allocated>MaxMappings)throw new NotSupportedException($"稀疏镜像超过 {MaxMappings:N0} 个已分配分片的读取上限。");
        return ((int)full+2,(int)allocated);
    }

    internal bool TryLocate(long index,out long offset)
    {
        // Lower bound of all ordinals for this logical band.
        ulong number=checked((uint)(index+1));
        int slot=Array.BinarySearch(locations,0,Details.SuppliedBands,number<<32);
        if(slot<0)slot=~slot;
        if(slot==Details.SuppliedBands || locations[slot]>>32!=number){offset=0;return false;}
        offset=BandAt(unchecked((int)locations[slot]));
        return true;
    }

    internal void Recheck(ISource file,CancellationToken cancel)
    {
        Span<byte> current=stackalloc byte[HeaderSize];
        for(int i=0;i<tables.Length;i++)
        {
            cancel.ThrowIfCancellationRequested();
            file.Read(TableAt(i),current);
            cancel.ThrowIfCancellationRequested();
            if(!current.SequenceEqual(tables[i]))throw new IOException("稀疏镜像的分片索引已变化，请重新打开。");
        }
    }
}

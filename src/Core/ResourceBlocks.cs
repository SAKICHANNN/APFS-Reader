using System.Buffers;
using System.Security.Cryptography;
using static Apfs.Core.Bytes;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Core;

internal sealed partial class Compression
{
    const int Batch=16;
    readonly record struct Member(long Offset,int Length);
    readonly record struct Index(int Count,long Table,long Origin,long Minimum,long End,bool Legacy);

    Index LoadIndex(ISource source)
    {
        int count=checked((int)((length+Unit-1)/Unit));
        if(algorithm!=4)
        {
            long end=(count+1L)*4;
            Need(forkSize>end,"资源分支没有完整的偏移表。");
            return new(count,0,0,end,forkSize,false);
        }
        Span<byte> header=stackalloc byte[16];
        ReadFork(source,0,header);
        long data=ReadUInt32BigEndian(header),map=ReadUInt32BigEndian(header[4..]),
            dataLength=ReadUInt32BigEndian(header[8..]),mapLength=ReadUInt32BigEndian(header[12..]);
        Need(data>=16 && dataLength>8+count*8L,"资源分支头的长度无效。");
        Bounds.Require(forkSize,data,dataLength);
        if(mapLength>0)
        {
            Bounds.Require(forkSize,map,mapLength);
            Need(map>=16 && (map>=data+dataLength || map+mapLength<=data),"资源分支目录与文件数据重叠。");
        }
        ReadFork(source,data,header[..8]);
        long size=ReadUInt32BigEndian(header);
        Need(size>4+count*8L && size<=dataLength-4 && ReadUInt32LittleEndian(header[4..])==count,
            "压缩资源的长度或块数不符。");
        return new(count,data+8,data+4,data+8+count*8L,data+4+size,true);
    }

    // A plausible pair of offsets is not sufficient for a random read. A
    // distant inversion can make it address another member's valid bytes.
    // Validate the whole descriptor table before the first delivery and at
    // the start of every full pass. Keep only the layout and page hashes,
    // never compressed file data, decoded bytes or stale block addresses.
    const int EntriesPerPage=2048;
    const int DigestBytes=SHA256.HashSizeInBytes;
    sealed record TableProof(Index Layout,byte[] Digests);
    TableProof? accepted;

    static int PageCount(Index i)=>(i.Count+EntriesPerPage-1)/EntriesPerPage;
    static int PageLength(Index i,int page)=>Math.Min(EntriesPerPage,i.Count-page*EntriesPerPage);
    static int TableBytes(Index i,int members)=>i.Legacy?members*8:(members+1)*4;

    static Member Descriptor(Index index,ReadOnlySpan<byte> bytes,int slot)
    {
        var pair=bytes[(slot*(index.Legacy?8:4))..];
        long position=index.Origin+ReadUInt32LittleEndian(pair);
        long next=ReadUInt32LittleEndian(pair[4..]);
        long size=index.Legacy?next:next-position;
        Need(position>=index.Minimum && size is >0 and <=Unit+4096 && position<=index.End-size,
            "压缩块存在越界或长度异常。");
        return new(position,(int)size);
    }

    void FetchPage(ISource source,Index index,int page,Span<byte> scratch,Span<byte> digest)
    {
        long position=index.Table+(long)page*EntriesPerPage*(index.Legacy?8:4);
        var bytes=scratch[..TableBytes(index,PageLength(index,page))];
        ReadFork(source,position,bytes);
        SHA256.HashData(bytes,digest);
    }

    TableProof InspectTable(ISource source,Index index,Span<byte> scratch)
    {
        int pages=PageCount(index);
        byte[] digests=new byte[pages*DigestBytes];
        long priorEnd=index.Minimum;
        for(int page=0;page<pages;page++)
        {
            FetchPage(source,index,page,scratch,digests.AsSpan(page*DigestBytes,DigestBytes));
            int count=PageLength(index,page);
            for(int j=0;j<count;j++)
            {
                var member=Descriptor(index,scratch,j);
                // Modern pages include their shared boundary offset twice.
                // A different reading of the same word is also a mismatch.
                Need(index.Legacy?member.Offset>=priorEnd:member.Offset==priorEnd,
                    "压缩块次序、起点或相邻边界不一致。");
                priorEnd=member.Offset+member.Length;
            }
        }
        Need(index.Legacy || priorEnd==index.End,"压缩偏移表末项与分支长度不符。");
        var proof=new TableProof(index,digests);
        var other=Interlocked.CompareExchange(ref accepted,proof,null);
        if(other==null)return proof;
        Need(other.Layout==index && digests.AsSpan().SequenceEqual(other.Digests),
            "压缩块表在读取过程中发生变化。");
        return other;
    }

    void CheckedPage(ISource source,TableProof proof,int page,Span<byte> scratch)
    {
        Span<byte> digest=stackalloc byte[DigestBytes];
        FetchPage(source,proof.Layout,page,scratch,digest);
        Need(digest.SequenceEqual(proof.Digests.AsSpan(page*DigestBytes,DigestBytes)),
            "压缩块表在读取过程中发生变化。");
    }

    internal override void Read(ISource source,long offset,Span<byte> buffer)
    {
        Bounds.Require(length,offset,buffer.Length);
        if(buffer.IsEmpty)return;
        var index=LoadIndex(source);
        int size=TableBytes(index,PageLength(index,0));
        byte[] scratch=ArrayPool<byte>.Shared.Rent(size);
        try
        {
            var table=scratch.AsSpan(0,size);
            var proof=Volatile.Read(ref accepted);
            int current=-1;
            if(proof==null || offset==0)
            {
                proof=InspectTable(source,index,table);
                current=PageCount(index)-1;
            }
            Need(index==proof.Layout,"压缩资源分支的布局在读取过程中发生变化。");
            Span<Member> chunk=stackalloc Member[Batch];
            while(!buffer.IsEmpty)
            {
                int first=(int)(offset/Unit);
                int page=first/EntriesPerPage,slot=first%EntriesPerPage;
                if(page!=current)
                {
                    CheckedPage(source,proof,page,table);
                    current=page;
                }
                int count=(int)Math.Min(Math.Min(Batch,PageLength(index,page)-slot),
                    (buffer.Length+(offset%Unit)+Unit-1)/Unit);
                for(int i=0;i<count;i++)chunk[i]=Descriptor(index,table,slot+i);
                ReadMembers(source,chunk[..count],ref offset,ref buffer);
            }
        }
        finally{ArrayPool<byte>.Shared.Return(scratch,true);}
    }

    void ReadMembers(ISource source,scoped ReadOnlySpan<Member> chunk,ref long offset,ref Span<byte> buffer)
    {
        int count=chunk.Length;
        for(int i=0;i<count;)
        {
            long start=chunk[i].Offset;
            int bytes=chunk[i].Length,limit=i+1;
            while(limit<count && chunk[limit].Offset==start+bytes && bytes+chunk[limit].Length<=1024*1024)
                bytes+=chunk[limit++].Length;
            bool multiple=limit>i+1;
            byte[] read=multiple?ArrayPool<byte>.Shared.Rent(bytes):GC.AllocateUninitializedArray<byte>(bytes);
            try
            {
                ReadFork(source,start,read.AsSpan(0,bytes));
                while(i<limit)
                {
                    var address=chunk[i++];
                    var packed=multiple?read.AsSpan((int)(address.Offset-start),address.Length).ToArray():read;
                    int at=(int)(offset%Unit);
                    int expected=(int)Math.Min(length-offset+at,Unit);
                    var decoded=Decode(algorithm,packed,expected);
                    int take=Math.Min(buffer.Length,expected-at);
                    decoded.AsSpan(at,take).CopyTo(buffer);
                    offset+=take;
                    buffer=buffer[take..];
                }
            }
            finally{if(multiple)ArrayPool<byte>.Shared.Return(read,true);}
        }
    }
}

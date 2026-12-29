using static Apfs.Core.Bytes;
namespace Apfs.Core;

/// decmpfs itself occupies an attribute stream with a 16-byte header and
/// no payload. The raw fork is part of this one file, not a second export.
/// Enumeration records both mappings without touching their data bytes.
internal sealed class ExternalForkCompression : Content
{
    readonly ExtentData header;
    readonly Content fork;
    readonly long forkBytes,length;
    readonly object gate=new();
    Compression? decoder;
    ulong signature;
    internal override ExtentData? Mapping=>fork.Mapping;
    internal override ExtentData HeaderMapping=>header;
    internal override string Description=>"外置压缩头与资源分支";
    internal override AllocationCheck Allocation
    {
        get
        {
            var a=header.Allocation;
            var b=fork.Allocation;
            if(a==AllocationCheck.IndexOverlap || b==AllocationCheck.IndexOverlap)return AllocationCheck.IndexOverlap;
            if(a==AllocationCheck.Conflict || b==AllocationCheck.Conflict)return AllocationCheck.Conflict;
            if(a==AllocationCheck.NotChecked || b==AllocationCheck.NotChecked)return AllocationCheck.NotChecked;
            if(a==AllocationCheck.Shared || b==AllocationCheck.Shared)return AllocationCheck.Shared;
            return a==AllocationCheck.NoExternalData?b:a;
        }
    }

    internal ExternalForkCompression(FileTree tree,FileTree.Forks attr,ulong id,bool clone,long length)
    {
        this.length=length;
        forkBytes=attr.Resource?.Length??attr.ResourceSize;
        Need(attr.CompressionId!=0 && attr.CompressionSize==16 && length>0 && length<=uint.MaxValue*16L,
            "外置压缩头或原始长度不符合要求。");
        Need(forkBytes>0 && forkBytes<=uint.MaxValue && (attr.Resource!=null || attr.ResourceId!=0) &&
            attr.CompressionId!=attr.ResourceId,"外置压缩头缺少独立的压缩资源分支。");
        header=tree.Stream(attr.CompressionId,16,attributeOwner:id,clone:clone);
        fork=attr.Resource==null?tree.Stream(attr.ResourceId,forkBytes,attributeOwner:id,clone:clone):attr.Resource;
        if(fork.Mapping is {} body)CheckSeparate(header.Parts,body.Parts);
    }

    // Both streams may name this inode as their owner. That alone cannot
    // exclude an alias of the same physical page under two stream IDs.
    static void CheckSeparate(ReadOnlySpan<Run> head,ReadOnlySpan<Run> body)
    {
        const string issue="压缩头和资源分支的物理位置重叠。";
        Need(!head.IsEmpty && !body.IsEmpty,"外置压缩数据的区段缺失。");
        if(head.Length==1)
        {
            var h=head[0];
            foreach(var b in body)Need(b.Physical+b.Count<=h.Physical || h.Physical+h.Count<=b.Physical,issue);
            return;
        }
        // Rare preallocation. Compare all backing ranges without a quadratic walk.
        var sorted=head.ToArray();
        Array.Sort(sorted,static (a,b)=>a.Physical.CompareTo(b.Physical));
        for(int i=1;i<sorted.Length;i++)
            Need(sorted[i-1].Physical+sorted[i-1].Count<=sorted[i].Physical,"压缩头的区段发生重叠。");
        foreach(var b in body)
        {
            long end=b.Physical+b.Count;
            int l=0,r=sorted.Length;
            while(l<r)
            {
                int m=l+(r-l)/2;
                if(sorted[m].Physical<end)l=m+1;else r=m;
            }
            Need(l==0 || sorted[l-1].Physical+sorted[l-1].Count<=b.Physical,issue);
        }
    }

    Compression Open(ISource source)
    {
        // Serialize first use with revalidation. Keep the verified decoder
        // (including its table proof), never decoded data or read-ahead bytes.
        lock(gate)
        {
            Span<byte> raw=stackalloc byte[16];
            header.Read(source,0,raw);
            ReadOnlySpan<byte> b=raw;
            if(decoder!=null)
            {
                if(b.U64(0)!=signature || b.I64(8)!=length)
                    throw new IOException("外置压缩头在读取期间发生变化，已停止读取此卷。");
                return decoder;
            }
            Need(b[..4].SequenceEqual("fpmc"u8) && b.I64(8)==length,"外置压缩头与文件记录不一致。");
            uint codec=b.U32(4);
            Need(codec is 4 or 8 or 10 or 12 or 14,"外置压缩头没有可用的资源分支解码方式。");
            if(codec is 8 or 12 && !NativeDecoder.Available)
                throw new InvalidDataException("此版本缺少 LZVN / LZFSE 解码组件。");
            signature=b.U64(0);
            return decoder=new Compression((int)codec,fork,forkBytes,length);
        }
    }

    internal override void Read(ISource source,long offset,Span<byte> buffer)
    {
        Bounds.Require(length,offset,buffer.Length);
        if(buffer.IsEmpty)return;
        if(MappingRestriction is {} restriction)throw new InvalidDataException(restriction);
        Open(source).Read(source,offset,buffer);
    }
}

using System.Buffers;
using System.Collections.Immutable;

namespace Apfs.Mount;

// 必须完整填充请求范围，源不可读时抛出异常。
internal delegate void WorkspaceBaseRead(long offset,Span<byte> destination);

// Blocks 的键是从 0 开始的逻辑页号。存在本地块的页完全取代源页，
// 块只存有效前缀，其后为零。缺页只在 SourceLimit 以内继承源文件。
// JSON 构造时冻结输入，导出时提供副本。派生版本只复制修改路径上的树节点。
internal sealed partial record WorkspaceData(long Length,long SourceLimit,SortedDictionary<long,WorkspaceChunk> Blocks)
{
    internal const int Page=65536;
    // Count local overrides, not inherited pages or zero-filled holes.
    // Ordinary data and JSON inputs keep the existing 16 GiB budget.
    // A v3 local manifest can describe twice as many page overrides.
    internal const int LegacyBlocks=1<<16;
    internal const int MaxBlocks=1<<18;
    internal const int WideBlocks=1<<19;
    public long Length {get;}=Length;
    public long SourceLimit {get;}=SourceLimit;
    readonly ImmutableSortedDictionary<long,WorkspaceChunk> pages=Freeze(Blocks);
    public SortedDictionary<long,WorkspaceChunk> Blocks=>new(pages);
    internal int BlockCount=>pages.Count;
    // 编码时直接遍历冻结的有序索引。Blocks 仍只向调用方提供独立副本。
    internal ImmutableSortedDictionary<long,WorkspaceChunk> PageIndex=>pages;

    static ImmutableSortedDictionary<long,WorkspaceChunk> Freeze(SortedDictionary<long,WorkspaceChunk>? input)
    {
        if(input==null || input.Count>MaxBlocks)throw new InvalidDataException("本地改动页表缺失或超出单文件上限。");
        return input.ToImmutableSortedDictionary();
    }

    WorkspaceData(long length,long limit,ImmutableSortedDictionary<long,WorkspaceChunk> index)
        :this(length,limit,new SortedDictionary<long,WorkspaceChunk>())=>pages=index;

    // The binary reader and repacker know the manifest profile. Keep
    // the general constructor and JSON limit independent from that path.
    internal static WorkspaceData FromPages(long length,long limit,SortedDictionary<long,WorkspaceChunk> input,bool wide)
    {
        if(!wide || input.Count<=MaxBlocks)return new(length,limit,input);
        if(input.Count>WideBlocks)throw new InvalidDataException("The local file has too many page records.");
        return new(length,limit,input.ToImmutableSortedDictionary());
    }

    internal static WorkspaceData Original(long sourceLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sourceLength);
        return new(sourceLength,sourceLength,ImmutableSortedDictionary<long,WorkspaceChunk>.Empty);
    }

    internal void ValidateLength(long originalLength)
    {
        if(originalLength<0 || Length<0 || SourceLimit<0 || SourceLimit>Length || SourceLimit>originalLength)
            throw new InvalidDataException("文件长度或原始内容范围无效。");
    }

    // WorkspaceLog 每页 4072 字节载荷，首块另有 36 字节长度与摘要。
    internal static long LogPages(int length)=>(length+36L+4071)/4072;

    // 调用方先验证文件长度。写清单时直接复用严格解码出的摘要，不再逐字符预扫。
    internal void ValidateBlock(long number,WorkspaceChunk chunk,Span<byte> digest)
    {
        if(number<0 || Length==0 || number>(Length-1)/Page)
            throw new InvalidDataException("本地改动页超出文件范围。");
        long start=number*Page;
        if(chunk.Length is <1 or >Page || chunk.Length>Length-start ||
            chunk.Length<Math.Min(Page,SourceLimit-start) ||
            chunk.Offset<4096 || chunk.Offset%4096!=0 ||
            chunk.Offset>long.MaxValue-LogPages(chunk.Length)*4096 ||
            chunk.Sha256 is not {Length:64} ||
            Convert.FromHexString(chunk.Sha256,digest,out int consumed,out int written)!=OperationStatus.Done ||
            consumed!=64 || written!=32)
            throw new InvalidDataException("本地改动块的长度、位置或摘要无效。");
    }

    internal void Validate(long originalLength)
    {
        ValidateLength(originalLength);
        Span<byte> digest=stackalloc byte[32];
        foreach(var (number,chunk) in pages)ValidateBlock(number,chunk,digest);
    }

    static void FromSource(WorkspaceBaseRead? source,long offset,Span<byte> dest)
    {
        if(dest.IsEmpty)return;
        if(source==null)throw new IOException("需要原始文件内容，当前没有可读的源文件。");
        source(offset,dest);
    }

    internal int Read(WorkspaceLog log,WorkspaceBaseRead? source,long offset,Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if(offset>=Length || buffer.IsEmpty)return 0;
        int count=(int)Math.Min(buffer.Length,Length-offset);
        byte[]? scratch=null;
        try
        {
            int done=0;
            while(done<count)
            {
                long at=offset+done;
                int within=(int)(at%Page);
                int n=Math.Min(count-done,Page-within);
                if(pages.TryGetValue(at/Page,out var chunk))
                {
                    var dest=buffer.Slice(done,n);
                    if(within==0 && n==Page && chunk.Length==Page && count-done>=2*Page)
                        n=ReadAdjacent(log,at/Page,chunk,buffer.Slice(done,count-done));
                    else if(within==0 && n==chunk.Length)log.Read(chunk,dest);
                    else
                    {
                        int take=Math.Clamp(chunk.Length-within,0,n);
                        if(take>0)
                        {
                            scratch??=ArrayPool<byte>.Shared.Rent(Page);
                            log.Read(chunk,scratch.AsSpan(0,chunk.Length));
                            scratch.AsSpan(within,take).CopyTo(dest);
                        }
                        dest[take..].Clear();
                    }
                }
                else
                {
                    // 在本次读取窗口内合并缺页，遇到本地页即停。让源一次核验连续内容，
                    // 不跨请求保留数据，也不读取已截断的原始尾部。
                    int limit=Math.Min(count-done,1<<20);
                    if(pages.Count==0)n=limit;
                    else while(n<limit && !pages.ContainsKey((at+n)/Page))
                        n+=Math.Min(Page,limit-n);
                    var dest=buffer.Slice(done,n);
                    int take=(int)Math.Clamp(SourceLimit-at,0,n);
                    FromSource(source,at,dest[..take]);
                    dest[take..].Clear();
                }
                done+=n;
            }
            return count;
        }
        catch{buffer[..count].Clear();throw;}
        finally{if(scratch!=null)ArrayPool<byte>.Shared.Return(scratch,true);}
    }

    // The tree checks offset/length first. Count only newly materialized
    // logical pages, but charge every replaced prefix to the append-only log.
    internal (int Blocks,long Bytes) WriteCost(long offset,int length)
    {
        if(length==0)return (pages.Count,0);
        long end=offset+length;
        int blocks=pages.Count;
        long physical=0;
        for(long i=offset/Page;i<=(end-1)/Page;i++)
        {
            long start=i*Page;
            bool local=pages.TryGetValue(i,out var old);
            if(!local)blocks++;
            int kept=local?old.Length:(int)Math.Clamp(SourceLimit-start,0,Page);
            int to=(int)Math.Min(Page,end-start);
            physical+=LogPages(Math.Max(kept,to))*4096;
        }
        return (blocks,physical);
    }

    internal (int Blocks,long Bytes) ResizeCost(long length)
    {
        if(length>=Length)return (pages.Count,0);
        if(length==0)return (0,0);
        long last=(length-1)/Page;
        int keep=(int)(length-last*Page);
        int blocks=0;
        foreach(var pair in pages)
        {
            if(pair.Key>last)break;
            blocks++;
        }
        long bytes=pages.TryGetValue(last,out var old) && old.Length>keep?LogPages(keep)*4096:0;
        return (blocks,bytes);
    }

    internal WorkspaceData Write(WorkspaceLog log,WorkspaceBaseRead? source,long offset,ReadOnlySpan<byte> bytes,
        bool wide=false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if(bytes.IsEmpty)return this;
        if(offset>long.MaxValue-bytes.Length)throw new ArgumentOutOfRangeException(nameof(offset),"写入超出文件长度范围。");
        long end=offset+bytes.Length;
        long first=offset/Page,last=(end-1)/Page;
        int budget=wide?WideBlocks:MaxBlocks;
        if(pages.Count>budget)throw new IOException("The file requires a larger local drive.");
        if(last-first+1>budget-pages.Count)
        {
            int count=pages.Count;
            for(long i=first;i<=last;i++)
                if(!pages.ContainsKey(i) && ++count>budget)
                    throw new IOException($"本地改动超过每个文件 {budget} 个数据块的上限。");
        }

        var index=pages.ToBuilder();
        byte[]? scratch=null;
        try
        {
            while(!bytes.IsEmpty)
            {
                long number=offset/Page,start=number*Page;
                int from=(int)(offset-start);
                int n=Math.Min(Page-from,bytes.Length),to=from+n;
                bool local=pages.TryGetValue(number,out var old);
                int kept=local?old.Length:(int)Math.Clamp(SourceLimit-start,0,Page);
                if(from==0 && to>=kept)
                {
                    // 已有内容全部被覆盖，无需读取源或历史块。
                    index[number]=log.Append(bytes[..n]);
                }
                else
                {
                    scratch??=ArrayPool<byte>.Shared.Rent(Page);
                    var payload=scratch.AsSpan(0,Math.Max(kept,to));
                    if(local)log.Read(old,payload[..kept]);
                    else
                    {
                        FromSource(source,start,payload[..Math.Min(from,kept)]);
                        if(to<kept)FromSource(source,start+to,payload[to..kept]);
                    }
                    if(from>kept)payload[kept..from].Clear();
                    bytes[..n].CopyTo(payload[from..]);
                    index[number]=log.Append(payload);
                }
                offset+=n;
                bytes=bytes[n..];
            }
            return AfterWrite(Math.Max(Length,end),index.ToImmutable(),first,last);
        }
        finally{if(scratch!=null)ArrayPool<byte>.Shared.Return(scratch,true);}
    }

    internal WorkspaceData Resize(WorkspaceLog log,WorkspaceBaseRead? source,long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if(length==Length)return this;
        if(length>Length)return new(length,SourceLimit,pages);
        if(length==0)return Original(0);

        long last=(length-1)/Page;
        var index=pages.RemoveRange(pages.Keys.Where(k=>k>last));
        int keep=(int)(length-last*Page);
        if(index.TryGetValue(last,out var old) && old.Length>keep)
        {
            // 只截短本地尾块。没有本地块时降低继承上界即可，不必读取原始内容。
            byte[] scratch=ArrayPool<byte>.Shared.Rent(old.Length);
            try
            {
                log.Read(old,scratch.AsSpan(0,old.Length));
                index=index.SetItem(last,log.Append(scratch.AsSpan(0,keep)));
            }
            finally{ArrayPool<byte>.Shared.Return(scratch,true);}
        }
        return new(length,Math.Min(length,SourceLimit),index);
    }
}

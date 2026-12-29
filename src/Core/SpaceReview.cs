using System.Numerics;
using System.Security.Cryptography;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

/// Completion refers only to the active checkpoint's allocation metadata.
/// The source may still have unreadable or stale data, missing paths, etc.
public sealed record SpaceReview(ulong Checkpoint,long ReportedFreeBytes,long? CountedFreeBytes,
    long MetadataBytes,int AddressTables,int Groups,int Chunks,int Maps,int CountMismatches,
    long FreeReservedBlocks,string? Failure)
{
    public int ComparedStreams {get;init;}
    public int BlockedStreams {get;init;}
    public int BlockedFiles {get;init;}
    public int BlockedAttributes {get;init;}
    public int BlockedCandidates {get;init;}
    // Distinct blocks referenced by this catalog's indexes, excluding fixed
    // reservations already counted in FreeReservedBlocks.
    public long FreeIndexBlocks {get;init;}
    public bool Complete=>Failure==null && CountedFreeBytes.HasValue;
    public bool Consistent=>Complete && CountedFreeBytes==ReportedFreeBytes &&
        CountMismatches==0 && FreeReservedBlocks==0 && FreeIndexBlocks==0 && BlockedStreams==0;
}

/// The validated index would require more bitmap data than the allocation
/// review permits. No chunk bitmaps were read and no result was published.
public sealed class SpaceBudgetExceededException : NotSupportedException
{
    public long MetadataBytes {get;}
    public long RequiredBytes {get;}

    internal SpaceBudgetExceededException(long metadata,long required)
        :base("分配表和所需位图合计超过 512 MiB，已在读取块组位图前停止。")
        =>(MetadataBytes,RequiredBytes)=(metadata,required);
}

public sealed partial class Selection
{
    public SpaceReview CheckSpace(Catalog catalog,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
        =>CheckSpaceCore(catalog,false,cancel,progress);

    /// Explicit alternative only for plans marked CanTryWithinBudget. Validate
    /// the allocation indexes and count all referenced bitmap pages before
    /// reading any chunk bitmap. If the 512 MiB metadata budget would be
    /// exceeded, throw NotSupportedException without publishing a partial
    /// result. A changed source still invalidates the view.
    public SpaceReview CheckSpaceWithinBudget(Catalog catalog,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
        =>CheckSpaceCore(catalog,true,cancel,progress);

    SpaceReview CheckSpaceCore(Catalog catalog,bool trial,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        if(!ReferenceEquals(Space,catalog.Space))throw new ArgumentException("卷与空间记录不属于同一个视图。");
        if(Space.Pool==null || !(trial?Space.Plan.CanTryWithinBudget:Space.Plan.Supported))
            throw new NotSupportedException(Space.Plan.Unavailable??"当前计划可直接核对，无需按实际位图数量试算。");
        if(Monitor.IsEntered(catalog.Access) || !Monitor.TryEnter(catalog.Access))
            throw new InvalidOperationException("此卷已经在核对分配表。");
        try
        {
            catalog.Verify(true,cancel);
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            SpaceDecision result;
            try{result=new SpaceReader(disk,catalog,Space.Pool,Space,cancel,progress,digest).Run();}
            catch(SpaceBudgetExceededException)
            {
                // A budget refusal must not hide a source change while the
                // caller continues browsing this view.
                catalog.Verify(true,cancel);
                throw;
            }
            catalog.Verify(true,cancel);
            cancel.ThrowIfCancellationRequested();
            catalog.Access.Publish(catalog,result,cancel);
            return result.Review;
        }
        catch(IOException e){catalog.Invalidate(e);throw;}
        finally{Monitor.Exit(catalog.Access);}
    }
}

internal sealed class SpaceReader(Blocks disk,Catalog catalog,SpacePool pool,ContainerSpace space,
    CancellationToken cancel,IProgress<ScanProgress>? progress,IncrementalHash digest)
{
    readonly record struct Page(long Block,int Index,ulong Xid);
    readonly record struct Chunk(int Length,int ExpectedFree);
    delegate void Consume(Page page,ReadOnlySpan<byte> data);
    readonly HashSet<long> visited=[];
    readonly long limit=Math.Min(pool.Plan.MaximumBytes,SpacePool.Budget);
    readonly byte[] inUse=new byte[checked(disk.Size*pool.PoolPages)];
    readonly int perChunk=disk.Size*8;
    readonly List<Page> groups=new(pool.Groups);
    readonly List<Page> maps=[];
    readonly Chunk[] chunks=new Chunk[checked((int)pool.Plan.Chunks)];
    readonly SpaceTargets targets=new(catalog,checked((int)pool.Plan.Chunks),cancel);
    readonly ulong[] groupXids=new ulong[pool.Groups];
    readonly ulong[] tableXids=new ulong[pool.Tables];
    readonly (long First,long End)[] reserved=[..disk.Reservations(),(pool.MapStart,pool.MapEnd),(pool.Start,pool.End)];
    int tablesRead,groupsRead,mapsRead,countsOff,processed;
    long metadata,free,reservedFree,indexFree;
    internal SpaceDecision Run()
    {
        string? failure=null;
        try
        {
            progress?.Report(new("整理待核对的文件区段",0));
            cancel.ThrowIfCancellationRequested();
            targets.Prepare();
            Index();
            cancel.ThrowIfCancellationRequested();
            // Each referenced page was claimed exactly once. Batching never
            // reads a gap, so we now know the exact remaining I/O cost.
            long required=checked(metadata+(long)maps.Count*disk.Size);
            if(required>limit)
            {
                if(catalog.SpaceReview?.Complete==true)
                    throw new IOException("相同检查点的分配表在两次核对之间发生变化，已停止读取。");
                throw new SpaceBudgetExceededException(metadata,required);
            }
            progress?.Report(new("核对分配位图",0,maps.Count));
            Batches(maps,Bitmap);
            Need(processed==chunks.Length,"块组覆盖不完整。");
        }
        catch(Exception ex)when(ex is InvalidDataException or OverflowException)
        {
            failure=ex is OverflowException?"分配记录超出支持范围。":ex.Message;
        }
        return targets.Finish(new(space.Checkpoint,space.FreeBytes!.Value,failure==null?checked(free*disk.Size):null,
            metadata,tablesRead,groupsRead,processed,mapsRead,countsOff,reservedFree,failure){FreeIndexBlocks=indexFree},
            failure==null?Convert.ToHexString(digest.GetHashAndReset()):null);
    }

    void Read(long block,Span<byte> dst)
    {
        cancel.ThrowIfCancellationRequested();
        Need(dst.Length<=limit-metadata,"分配表读取超出计划上限。");
        catalog.Verify(false,cancel);
        disk.Source.Read(checked(block*disk.Size),dst);
        Span<byte> header=stackalloc byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(header,block);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header[8..],dst.Length);
        digest.AppendData(header);
        digest.AppendData(dst);
        metadata+=dst.Length;
    }

    // Resolve the active internal-pool bitmap before following *any* link
    // into it. Writers can leave earlier generations elsewhere in the pool.
    void Index()
    {
        progress?.Report(new("检查空间管理对象",0));
        var buffer=new byte[pool.Length];
        Read(pool.Manager,buffer);
        if(!SHA256.HashData(buffer).AsSpan().SequenceEqual(pool.Digest))
            throw new IOException("空间管理对象与打开卷时的记录不一致，已停止读取。");
        ReadOnlySpan<byte> sm=buffer;
        for(int i=0;i<pool.PoolPages;i++)
            Read(pool.MapStart+sm.U16(pool.PoolOffset+i*2),inUse.AsSpan(i*disk.Size,disk.Size));
        Need(Count(inUse,checked((int)(pool.End-pool.Start)),inUse.Length*8)==0,"管理位图的末尾包含越界标记。");
        List<Page> top=pool.Tables>0?new(pool.Tables):groups;
        for(int i=0;i<(pool.Tables>0?pool.Tables:pool.Groups);i++)
            top.Add(Claim(sm.I64(pool.TopOffset+i*8),i,space.Checkpoint));
        if(pool.Tables>0)Batches(top,Table);
        Need(groups.Count==pool.Groups,"分配地址表没有覆盖全部索引。");
        progress?.Report(new("检查块组索引",0,groups.Count));
        Batches(groups,Group);
        for(int i=0;i<tableXids.Length;i++)
        {
            ulong max=0;
            for(int j=i*pool.TableWidth;j<Math.Min(groupXids.Length,(i+1)*pool.TableWidth);j++)
                max=Math.Max(max,groupXids[j]);
            Need(tableXids[i]==max,"分配地址表与下级版本不一致。");
        }
    }

    Page Claim(long block,int index,ulong xid)
    {
        Need(block>=pool.Start && block<pool.End,"分配表地址越出管理保留区。");
        int pos=checked((int)(block-pool.Start));
        Need((inUse[pos/8]&(1<<(pos%8)))!=0,"管理位图没有分配所引用的索引或位图。");
        Need(visited.Add(block),"分配记录重复指向同一管理块。");
        return new(block,index,xid);
    }

    // Gather adjacent physical reads, never filling a gap with a read of
    // unrequested bytes. Keep temporary memory independent of device size.
    void Batches(List<Page> pages,Consume accept)
    {
        cancel.ThrowIfCancellationRequested();
        if(pages.Count==0)return;
        pages.Sort(static (x,y)=>x.Block.CompareTo(y.Block));
        int group=Math.Min(pages.Count,1024*1024/disk.Size);
        byte[] buffer=new byte[group*disk.Size];
        for(int i=0;i<pages.Count;)
        {
            int count=1;
            while(count<group && i+count<pages.Count && pages[i+count].Block==pages[i].Block+count)count++;
            Read(pages[i].Block,buffer.AsSpan(0,count*disk.Size));
            for(int j=0;j<count;j++)accept(pages[i+j],buffer.AsSpan(j*disk.Size,disk.Size));
            i+=count;
            if(i==pages.Count || i%128<count)
                progress?.Report(new(pages==maps?"核对分配位图":pages==groups?"检查块组索引":"检查分配地址表",i,pages.Count));
        }
    }

    static ulong Header(Page p,ReadOnlySpan<byte> b,uint type,int length)
    {
        Blocks.Verify(b,type,p.Xid,(ulong)p.Block);
        Need(b.U32(28)==0 && b.U32(32)==p.Index && b.U32(36)==length && length>0,"分配索引页的编号、类型或数量不匹配。");
        return b.U64(16);
    }
    void Table(Page page,ReadOnlySpan<byte> b)
    {
        int start=page.Index*pool.TableWidth,n=Math.Min(pool.TableWidth,pool.Groups-start);
        ulong xid=tableXids[page.Index]=Header(page,b,0x40000006,n);
        for(int j=0;j<n;j++)groups.Add(Claim(b.I64(40+j*8),start+j,xid));
        tablesRead++;
    }

    void Group(Page page,ReadOnlySpan<byte> b)
    {
        int start=page.Index*pool.GroupWidth,n=Math.Min(pool.GroupWidth,chunks.Length-start);
        ulong newest=0,xid=groupXids[page.Index]=Header(page,b,0x40000007,n);
        for(int j=0;j<n;j++)
        {
            int i=start+j;
            var item=b.Slice(40+j*32,32);
            long at=(long)i*perChunk;
            int length=(int)Math.Min(perChunk,disk.Count-at);
            ulong version=item.U64(0);
            Need(version>0 && version<=xid && item.I64(8)==at && item.U32(16)==length &&
                 item.U32(20)<=length,"块组的版本、地址或数量无效。");
            newest=Math.Max(newest,version);
            chunks[i]=new(length,(int)item.U32(20));
            long bitmap=item.I64(24);
            if(bitmap==0)Tally(i,default);
            else maps.Add(Claim(bitmap,i,version));
        }
        Need(newest==xid,"块组索引与内容版本不一致。");
        groupsRead++;
    }

    void Bitmap(Page page,ReadOnlySpan<byte> b)
    {
        Tally(page.Index,b);
        mapsRead++;
    }
    void Tally(int i,ReadOnlySpan<byte> b)
    {
        var chunk=chunks[i];
        long at=(long)i*perChunk;
        if(!b.IsEmpty)Need(Count(b,chunk.Length,perChunk)==0,"末尾块组位图中有越界标记。");
        int available=chunk.Length-(b.IsEmpty?0:Count(b,0,chunk.Length));
        targets.Inspect(i,b,available);
        if(available!=chunk.ExpectedFree)countsOff++;
        free+=available;
        if(available>0)indexFree+=FreeIndex(catalog.Metadata,at,chunk.Length,b,reserved,cancel);
        foreach(var zone in reserved)
        {
            long begin=Math.Max(at,zone.First),end=Math.Min(at+chunk.Length,zone.End);
            if(begin>=end)continue;
            reservedFree+=end-begin-(b.IsEmpty?0:Count(b,(int)(begin-at),(int)(end-at)));
        }
        processed++;
    }

    // The catalog coalesces duplicate/adjacent references, including the two
    // pool ranges. Fixed reservations are disjoint by construction. Remove
    // just their intersection, even when a run continues past a reservation.
    internal static int FreeIndex(IndexCoverage index,long at,int length,ReadOnlySpan<byte> bits,
        ReadOnlySpan<(long First,long End)> reserved,CancellationToken cancel)
    {
        long end=checked(at+length);
        int sum=0,seen=0;
        foreach(var run in index.RangesFrom(at))
        {
            if(run.Start>=end)break;
            if((seen++&1023)==0)cancel.ThrowIfCancellationRequested();
            long a=Math.Max(run.Start,at),b=Math.Min(run.End,end);
            int missing=Free(bits,(int)(a-at),(int)(b-at));
            if(missing==0)continue;
            foreach(var zone in reserved)
            {
                long left=Math.Max(a,zone.First),right=Math.Min(b,zone.End);
                if(left<right)missing-=Free(bits,(int)(left-at),(int)(right-at));
            }
            sum+=missing;
        }
        return sum;

        static int Free(ReadOnlySpan<byte> map,int first,int last)
            =>last-first-(map.IsEmpty?0:Count(map,first,last));
    }

    // APFS numbers the low bit of the first byte first. Only the partial
    // leading/trailing bytes need individual bit tests.
    internal static int Count(ReadOnlySpan<byte> bytes,int first,int end)
    {
        int sum=0;
        while(first<end && (first&7)!=0){sum+=(bytes[first/8]>>(first&7))&1;first++;}
        for(;first<=end-64;first+=64)sum+=BitOperations.PopCount(bytes.U64(first/8));
        for(;first<=end-8;first+=8)sum+=BitOperations.PopCount((uint)bytes[first/8]);
        for(;first<end;first++)sum+=(bytes[first/8]>>(first&7))&1;
        return sum;
    }
}

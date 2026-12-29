using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

// Exact contiguous main block range [Start,End). XID 1 alone includes the
// shared snapshot tree. The caller binds this history to a trusted origin.
internal readonly record struct ChunkFrame(long Xid,int Start,int End);

// Allocation pages for the six-slot multi-chunk profiles.
// Checkpoint descriptors, main objects and the block-zero seal belong to
// the caller. Never apply a reused internal segment before retiring its NX.
internal static class ChunkSpace
{
    const int B=ChunkLayout.BlockSize,Chunk=ChunkLayout.ChunkSize;
    const int History=8;
    readonly record struct Run(long Released,int Start,int Count);

    internal static SortedDictionary<int,byte[]> Build(ChunkLayout layout,Func<int,byte[]> read,
        IReadOnlyList<ChunkFrame> history)
    {
        var frames=Capture(layout,history);
        Need(frames.Length>=2,"no predecessor");
        var target=frames[^1];
        var prior=frames.AsSpan(0,frames.Length-1);
        Validate(layout,read,prior);

        // Three selectable predecessor bitmaps each include two older
        // deferred runs. Even the unused tail of the target slot must be free.
        int end=target.Start+layout.VolumeWidth;
        foreach(var old in prior[Math.Max(0,prior.Length-5)..])
            Need(old.End<=target.Start || old.Start>=end,"main slot still claimed");
        var pages=Encode(layout,frames);
        foreach(var old in prior[Math.Max(0,prior.Length-2)..])
        {
            int at=layout.PoolStart(old.Xid),data=layout.Data(old.Xid);
            foreach(int page in pages.Keys)
                Need(page!=layout.Slot(old.Xid) && (page<at || page>=at+layout.PoolWidth) &&
                    (page<data || page>=data+4),"overlap with retained allocation metadata");
        }
        return pages;
    }

    internal static void Verify(ChunkLayout layout,Func<int,byte[]> read,IReadOnlyList<ChunkFrame> history)
        =>Validate(layout,read,Capture(layout,history));

    static ChunkFrame[] Capture(ChunkLayout g,IReadOnlyList<ChunkFrame> history)
    {
        ArgumentNullException.ThrowIfNull(g);
        ArgumentNullException.ThrowIfNull(history);
        int n=history.Count;
        Need(n is >=1 and <=History,"history length");
        var frames=new ChunkFrame[n];
        for(int i=0;i<n;i++)frames[i]=history[i];
        long last=frames[^1].Xid;
        Need(last>=1 && n==Math.Min(History,last),"incomplete history");
        for(int i=0;i<n;i++)
        {
            var f=frames[i];
            Need(f.Xid==last-(n-1-i),"history gap");
            if(f.Xid==1)Need(f.Start==g.Catalog && f.End==g.First,"initial main range");
            else Need(f.Start==g.VolumeStart(f.Xid) && f.End>=f.Start+7 && f.End<=f.Start+g.VolumeWidth,
                "misplaced, short or oversized main range");
        }
        return frames;
    }

    // For target G the oldest selectable predecessor G-3 defers the IP
    // range of G-5. That range holds bitmaps for main runs G-5..G-7.
    // Rebuild each exact page from all eight known frames, including every
    // queue byte, free counter and bitmap. Never follow a candidate pointer.
    static void Validate(ChunkLayout g,Func<int,byte[]> read,ReadOnlySpan<ChunkFrame> history)
    {
        ArgumentNullException.ThrowIfNull(read);
        for(int count=history.Length;count>=Math.Max(1,history.Length-2);count--)
        {
            long xid=history[count-1].Xid;
            foreach(var (block,expected) in Encode(g,history[..count]))
            {
                var page=read(block);
                if(page is not {Length:B} || !expected.AsSpan().SequenceEqual(page))
                    throw new InvalidDataException($"APFS space: unexpected page {block} at XID {xid}.");
                if(xid==1)g.ValidateInitialPage(block,page);
            }
        }
    }

    // All CIBs plus a compact sequence of bitmaps for nonempty chunks.
    // Count each chunk once even if separated runs share it.
    static int PoolUsed(ChunkLayout g,ReadOnlySpan<ChunkFrame> history)
    {
        Need(history.Length>=3 || history[0].Xid==1,"missing pool history");
        Span<bool> present=stackalloc bool[g.Chunks];
        present.Clear();
        present[0]=true; // reserved blocks and the permanent snapshot root
        foreach(var f in history[Math.Max(0,history.Length-3)..])
            present.Slice(f.Start/Chunk,(f.End-1)/Chunk-f.Start/Chunk+1).Fill(true);
        return g.Cibs+present.Count(true);
    }

    static SortedDictionary<int,byte[]> Encode(ChunkLayout g,ReadOnlySpan<ChunkFrame> history)
    {
        long xid=history[^1].Xid;
        int data=g.Data(xid);
        var pages=new SortedDictionary<int,byte[]>();
        var pool=new byte[B];
        pages.Add(g.Slot(xid),pool);
        var bits=new byte[g.Chunks][];
        var used=new int[g.Chunks];
        int free=g.Blocks;
        void Allocate(int start,int count)
        {
            Need(start>=0 && count>0 && count<=g.Blocks-start,"allocation outside container");
            while(count!=0)
            {
                int chunk=start/Chunk,at=start%Chunk;
                int take=Math.Min(count,g.ChunkBlocks(chunk)-at);
                Mark(bits[chunk]??=new byte[B],at,take);
                used[chunk]+=take;
                free-=take;
                count-=take;
                start+=take;
            }
        }

        Allocate(0,g.Catalog);
        Allocate(g.Snapshot,1);
        List<Run> ip=[],main=[];
        for(int i=Math.Max(0,history.Length-3);i<history.Length;i++)
        {
            var f=history[i];
            int address=g.PoolStart(f.Xid),count=PoolUsed(g,history[..(i+1)]);
            Mark(pool,address-g.Pool,count);
            bool old=f.Xid<xid;
            if(old)ip.Add(new(f.Xid+1,address,count));
            if(f.Xid==1)
            {
                int left=g.Snapshot-f.Start,right=f.End-g.Snapshot-1;
                Allocate(f.Start,left);
                Allocate(g.Snapshot+1,right);
                if(old)
                {
                    main.Add(new(2,f.Start,left));
                    main.Add(new(2,g.Snapshot+1,right));
                }
            }
            else
            {
                int length=f.End-f.Start;
                Allocate(f.Start,length);
                if(old)main.Add(new(f.Xid+1,f.Start,length));
            }
        }

        var sm=Manager(g,xid,free);
        int ordinal=0;
        for(int i=0;i<g.Cibs;i++)
        {
            int address=g.Cib(xid,i),n=g.CibEntries(i);
            W64(sm,384+i*8,address);
            var cib=Object(address,xid,0x40000007);
            W32(cib,32,i);
            W32(cib,36,n);
            for(int j=0;j<n;j++)
            {
                int chunk=i*ChunkLayout.ChunksPerCib+j,at=40+j*32,length=g.ChunkBlocks(chunk);
                W64(cib,at,xid);
                W64(cib,at+8,g.ChunkStart(chunk));
                W32(cib,at+16,length);
                W32(cib,at+20,length-used[chunk]);
                if(used[chunk]==0)continue;
                int bitmap=g.Bitmap(xid,ordinal++);
                W64(cib,at+24,bitmap);
                pages.Add(bitmap,bits[chunk]);
            }
            pages.Add(address,Seal(cib));
        }
        Need(g.Cibs+ordinal==PoolUsed(g,history) && free>=g.Blocks-g.Limit,"pool use or reserve");
        var reaper=Object(1025,xid,0x80000011);
        W64(reaper,32,1);
        W32(reaper,64,1);
        W32(reaper,108,B-112);
        pages.Add(data,Seal(reaper));
        pages.Add(data+2,Queue(sm,200,xid,1028,g.PoolQueueLimit,ip));
        pages.Add(data+3,Queue(sm,240,xid,1029,g.MainQueueLimit,main));
        pages.Add(data+1,Seal(sm));
        return pages;
    }

    // Apple File System Reference (2020-06-22), pp. 159–163.
    // The remaining 15 slots form a FIFO starting after the active slot.
    static byte[] Manager(ChunkLayout g,long xid,int free)
    {
        var p=Object(1024,xid,0x80000005);
        W32(p,32,B);W32(p,36,Chunk);W32(p,40,ChunkLayout.ChunksPerCib);W32(p,44,(B-40)/8);
        W64(p,48,g.Blocks);W64(p,56,g.Chunks);W32(p,64,g.Cibs);W64(p,72,free);
        W32(p,80,384);W32(p,128,384+8*g.Cibs);
        W32(p,148,g.SlotCount);W64(p,152,g.PoolCount);W32(p,160,1);W32(p,164,g.SlotCount);
        W64(p,168,g.PoolMap);W64(p,176,g.Pool);
        int slots=g.SlotCount,active=g.Slot(xid)-g.PoolMap,tail=(active+slots-1)%slots;
        W16(p,320,(active+1)%slots);W16(p,322,tail);
        W32(p,324,336);W32(p,328,344);W32(p,332,352);
        W64(p,336,xid);W16(p,344,active);
        for(int i=0;i<slots;i++)
            W16(p,352+2*i,i==active || i==tail?ushort.MaxValue:(i+1)%slots);
        return p;
    }

    // One fixed-width root per domain. Even the split initial main range
    // needs at most three entries. No single-block or implicit-value runs.
    static byte[] Queue(byte[] sm,int at,long xid,long id,int limit,List<Run> runs)
    {
        const int keys=56+576,end=B-40;
        Need(runs.Count<=3,"free queue overflow");
        var root=Object(id,xid,0x80000002,9);
        W16(root,32,7);W32(root,36,runs.Count);W16(root,42,576);
        W16(root,44,16*runs.Count);W16(root,46,end-keys-24*runs.Count);
        W16(root,48,ushort.MaxValue);W16(root,52,ushort.MaxValue);
        W32(root,end,12);W32(root,end+4,B);
        W32(root,end+8,16);W32(root,end+12,8);W32(root,end+16,16);W32(root,end+20,8);
        W64(root,end+24,runs.Count);W64(root,end+32,1);
        int total=0;
        for(int i=0;i<runs.Count;i++)
        {
            var run=runs[i];
            Need(run.Count>=2 && run.Released<=xid && (i==0 || runs[i-1].Released<run.Released ||
                runs[i-1].Released==run.Released && runs[i-1].Start+runs[i-1].Count<=run.Start),"queue run");
            W16(root,56+4*i,16*i);W16(root,58+4*i,8*(i+1));
            W64(root,keys+16*i,run.Released);W64(root,keys+16*i+8,run.Start);
            W64(root,end-8*(i+1),run.Count);
            total+=run.Count;
        }
        W64(sm,at,total);W64(sm,at+8,id);W64(sm,at+16,runs.Count==0?0:runs[0].Released);
        W16(sm,at+24,limit);
        return Seal(root);
    }

    static void Mark(Span<byte> bits,int start,int count)
    {
        Need(start>=0 && count>0 && count<=bits.Length*8-start,"invalid bitmap interval");
        while(count>0)
        {
            if(start%8==0 && count>=8)
            {
                int bytes=count/8;
                var whole=bits.Slice(start/8,bytes);
                Need(!whole.ContainsAnyExcept((byte)0),"overlapping allocation");
                whole.Fill(255);
                start+=8*bytes;
                count-=8*bytes;
            }
            else
            {
                int width=Math.Min(count,8-start%8);
                byte mask=(byte)(((1<<width)-1)<<(start%8));
                Need((bits[start/8]&mask)==0,"overlapping allocation");
                bits[start/8]|=mask;
                start+=width;
                count-=width;
            }
        }
    }

    static byte[] Object(long id,long xid,uint type,int subtype=0)
    {
        var page=new byte[B];
        W64(page,8,id);W64(page,16,xid);
        WriteUInt32LittleEndian(page.AsSpan(24),type);
        W32(page,28,subtype);
        return page;
    }

    static void Need(bool ok,string what)
    {
        if(!ok)throw new InvalidDataException("APFS space: "+what);
    }

    static void W16(byte[] p,int at,int value)=>WriteUInt16LittleEndian(p.AsSpan(at),checked((ushort)value));
    static void W32(byte[] p,int at,int value)=>WriteUInt32LittleEndian(p.AsSpan(at),checked((uint)value));
    static void W64(byte[] p,int at,long value)=>WriteUInt64LittleEndian(p.AsSpan(at),checked((ulong)value));
    static byte[] Seal(byte[] page)
    {
        const ulong mod=uint.MaxValue;
        ulong a=0,b=0;
        for(int i=8;i<B;i+=4)
        {
            a+=ReadUInt32LittleEndian(page.AsSpan(i));
            b+=a;
        }
        ulong low=mod-(a+b)%mod;
        WriteUInt64LittleEndian(page,low|((mod-(a+low)%mod)<<32));
        return page;
    }
}

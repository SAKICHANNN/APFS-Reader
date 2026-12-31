using Apfs.Core;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    readonly Allocation allocation;
    readonly ExistingVolume? prior;
    readonly int[] retired=[];
    internal int ReservedPages=>allocation.First;
    internal int DeferredPages=>allocation.Main.Runs.Sum(x=>x.Count);
    internal int FreePages=>allocation.Free;
    internal int[] ExpiringDescriptors=>[..retired];
    internal ulong? PreviousXid=>prior?.Checkpoint.Xid;
    internal bool Available(int index)=>allocation.Ordinary(index) &&
        !allocation.Held[index] && (prior==null || !prior.allocation.Held[index]);

    sealed record Allocation(int Map,int Manager,int Reaper,int InternalRoot,int MainRoot,
        int Slot,int Pool,int PoolEnd,int First,int[] Indexes,int[] PoolPages,FreeQueue Internal,FreeQueue Main,
        int Free,bool[] Held)
    {
        internal int PoolMap=>Pool-16;
        // Ordinary allocations can lie on either side of the pool and
        // its bitmap slots. A single extent must never straddle that range.
        internal bool Ordinary(int at,int count=1)=>at>=First && count>0 && count<=Held.Length-at &&
            (at>=PoolEnd || count<=PoolMap-at);
        internal bool Live(int page)=>Ordinary(page) && Held[page] && Main.Released(page)==0;
    }

    // Supported 4 KiB block profiles only. The Apple reference lists
    // sfq_tree_node_limit but leaves the sizing policy unspecified. Match
    // the independently checked formatter profiles (see Architecture).
    internal static (int Pool,int Main) QueueLimits(int blocks)
    {
        Need(blocks is >=1024 and <=16_777_216,"capacity outside supported queue profiles");
        int chunks=(blocks+Chunk-1)/Chunk;
        int main=blocks switch
        {
            <262_144=>(blocks+4543)/4544,
            <1_048_576=>116+(blocks-261_281)/2272,
            _=>512
        };
        // Two nodes would leave no room for a root with two children.
        return (chunks<=375?1:3,main==2?3:main);
    }

    // Require exactly the four known ephemeral objects. Their order and
    // positions are determined by the selected checkpoint map.
    Allocation InspectAllocation(SpacePool pool,SpaceReview review,CancellationToken cancel)
    {
        ulong xid=Checkpoint.Xid;
        var nx=Page((int)Checkpoint.Block);
        int descriptors=(int)nx.U32(104),data=(int)nx.U32(108);
        Need(nx.U64(112)==1 && descriptors>=8 && nx.U32(140)==2 &&
            nx.U64(120)==(ulong)(descriptors+1) && data>=12 && nx.U32(148)==4 &&
            pool.MapStart>=1L+descriptors+data && pool.MapEnd==pool.Start && pool.PoolPages==1 &&
            pool.Start==pool.MapStart+16 && pool.End==pool.Start+3*(Chunks+Groups) &&
            pool.End<BlockCount && pool.Length==B,"overlapping or unsupported space layout");
        int map=1+(int)nx.U32(136);
        var cp=Page(map);
        Need(cp.U32(28)==0 && cp.U32(32)==1 && cp.U32(36)==4 &&
             !cp[200..].ContainsAnyExcept((byte)0),"checkpoint map shape");
        var pending=new Dictionary<ulong,(int Block,uint Type,uint Subtype)>();
        var covered=new HashSet<int>();
        ulong high=nx.U64(88);
        Need(Volume.Id>=1024 && Volume.Id<high && nodes.Keys.All(id=>id>=1024 &&
            id!=Volume.Id && id<high),"object high water");
        for(int i=0;i<4;i++)
        {
            var row=cp.Slice(40+40*i,40);
            int at=Address(row.U64(32));
            ulong oid=row.U64(24);
            uint type=row.U32(0),subtype=row.U32(4);
            Need(row.U32(8)==B && row.U32(12)==0 && row.U64(16)==0 && oid>=1024 && oid<high &&
                oid!=Volume.Id && !nodes.ContainsKey(oid) && covered.Add(at) &&
                pending.TryAdd(oid,(at,type,subtype)),"checkpoint mapping collision");
            var p=Page(at);
            Blocks.Verify(p,type,xid,oid);
            Need(p.U64(16)==xid && p.U32(28)==subtype,"ephemeral version or subtype");
        }
        int Take(ulong oid,uint type,uint subtype=0)
        {
            Need(pending.Remove(oid,out var v) && v.Type==type && v.Subtype==subtype,
                "missing or ambiguous ephemeral object");
            return v.Block;
        }
        int manager=Take(nx.U64(152),0x80000005),reaper=Take(nx.U64(168),0x80000011);
        var reap=Page(reaper);
        Need(reap.U64(32)==1 && reap.U32(64)==1 && reap.U32(108)==B-112 &&
            !reap[40..64].ContainsAnyExcept((byte)0) && !reap[68..108].ContainsAnyExcept((byte)0) &&
            !reap[112..].ContainsAnyExcept((byte)0),"pending or unsupported reaper");
        var sm=Page(manager);
        Need(manager==pool.Manager && sm.U32(32)==B && sm.U32(36)==B*8 &&
            sm.U32(40)==GroupWidth && sm.U32(44)==507 && sm.U64(48)==(ulong)BlockCount &&
            sm.U64(56)==(ulong)Chunks && sm.U32(64)==Groups && sm.U32(68)==0 &&
            !sm[84..128].ContainsAnyExcept((byte)0) && sm.U32(128)==sm.U32(80)+8*Groups &&
            !sm[132..144].ContainsAnyExcept((byte)0) && !sm[184..200].ContainsAnyExcept((byte)0) &&
            !sm[280..320].ContainsAnyExcept((byte)0),"single device space manager");
        if(sm.U32(144)==1)
            Need(sm.U32(340)==2520 && !sm[344..2520].ContainsAnyExcept((byte)0),"active allocation zones");
        int internalRoot=Take(sm.U64(208),0x80000002,9),mainRoot=Take(sm.U64(248),0x80000002,9);
        int ringEnd=checked(1+descriptors+data);
        int start=(int)pool.Start,end=(int)pool.End;
        int first=pool.MapStart==ringEnd?end:ringEnd;
        var ip=ImageTree.DecodeQueue(Page(internalRoot),sm[200..240],sm.U64(208),xid,start,end);
        var main=ImageTree.DecodeQueue(Page(mainRoot),sm[240..280],sm.U64(248),xid,first,BlockCount);

        Need(QueueLimits(BlockCount)==(ip.Limit,main.Limit),"unsupported free queue limits");
        int slot=PoolSlot(sm,pool,xid);
        var held=new bool[BlockCount];
        // A gap between the checkpoint ring and the internal pool is
        // part of the main device. Verify its ordinary objects and free
        // bits just like those following the pool. Hold rejects overlaps,
        // including queued runs straddling a bitmap or pool boundary.
        Hold(held,0,ringEnd);
        Hold(held,(int)pool.MapStart,end-(int)pool.MapStart);
        foreach(int at in objects)Hold(held,at,1);
        foreach(var row in References.Records)
        {
            ReadOnlySpan<byte> k=row.Key,v=row.Value;
            Hold(held,(int)(k.U64(0)&Mask),(int)(v.U64(0)&Mask));
        }
        foreach(var run in main.Runs)Hold(held,run.Start,run.Count);
        int free=held.AsSpan().Count(false);
        Need((ulong)free==sm.U64(72),"unexplained allocation total");
        var (indexes,active)=ReadChunks(sm,pool,review.Maps,held,cancel);
        var internalBits=new bool[end-start];
        foreach(int index in active)Hold(internalBits,index-start,1);
        foreach(var run in ip.Runs)Hold(internalBits,run.Start-start,run.Count);
        CompareBits(internalBits,Page(slot));
        return new(map,manager,reaper,internalRoot,mainRoot,slot,start,end,first,indexes,active,ip,main,free,held);
    }

    static void Hold(bool[] used,int first,int count)
    {
        var range=used.AsSpan(first,count);
        Need(!range.Contains(true),"conflicting block ownership");
        range.Fill(true);
    }

    static void CompareBits(ReadOnlySpan<bool> held,ReadOnlySpan<byte> bits)
    {
        for(int i=0;i<B*8;i++)
            Need((i<held.Length && held[i])==((bits[i/8]&(1<<(i%8)))!=0),"unexplained bitmap bit");
    }

    static int PoolSlot(ReadOnlySpan<byte> sm,SpacePool pool,ulong xid)
    {
        // The core has checked bounds and disjointness of all four arrays.
        int active=sm.U16(pool.PoolOffset),links=(int)sm.U32(332);
        Need(sm.U64((int)sm.U32(324))==xid && sm.U16(links+2*active)==ushort.MaxValue,
            "active bitmap generation or link");
        int head=sm.U16(320),tail=sm.U16(322);
        var seen=new bool[16];
        seen[active]=true;
        for(int i=0;i<15;i++)
        {
            Need(head<16 && !seen[head] && (i==14)==(head==tail),"pool slot list");
            seen[head]=true;
            head=sm.U16(links+2*head);
        }
        Need(head==ushort.MaxValue,"pool slot terminator");
        return (int)pool.MapStart+active;
    }

    void CheckTransition(ExistingVolume old,CancellationToken cancel)
    {
        var current=allocation;
        var last=old.allocation;
        ulong xid=Checkpoint.Xid;
        var nx=Page((int)Checkpoint.Block);
        var before=Page((int)old.Checkpoint.Block);
        Need(old.Checkpoint.Xid+1==xid && old.Volume.Id==Volume.Id && old.Volume.Uuid==Volume.Uuid &&
            old.Volume.RootId==Volume.RootId && old.Names==Names && last.Pool==current.Pool &&
            last.PoolEnd==current.PoolEnd && last.First==current.First && last.Indexes.Length==current.Indexes.Length &&
            before[104..128].SequenceEqual(nx[104..128]) && before.U64(88)<=nx.U64(88) &&
            before.U32(128)==nx.U32(136) && before.U32(132)==nx.U32(144) && last.Slot!=current.Slot &&
            last.Internal.Oid==current.Internal.Oid && last.Main.Oid==current.Main.Oid,
            "nonconsecutive or incompatible predecessor");
        CheckRetainedData(old);
        foreach(int index in last.PoolPages)
            Need(current.Internal.Released(index)==xid,"unprotected predecessor pool");
        for(int i=current.First;i<BlockCount;i++)
        {
            if((i&0xFFFF)==0)cancel.ThrowIfCancellationRequested();
            if(!last.Held[i] || !last.Ordinary(i))continue;
            ulong was=last.Main.Released(i),now=current.Main.Released(i);
            if(was==0)
                Need(now==0?current.Held[i] && old.objects.Contains(i)==objects.Contains(i):now==xid,
                    "predecessor page reused or unprotected");
            else
                Need(!current.Held[i] || now==was,"deferred block reused or relabeled");
        }
    }
}

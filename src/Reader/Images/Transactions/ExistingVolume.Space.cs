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
    internal bool Available(int index)=>index>=allocation.First && index<BlockCount &&
        !allocation.Held[index] && (prior==null || !prior.allocation.Held[index]);

    sealed record Allocation(int Map,int Manager,int Reaper,int InternalRoot,int MainRoot,
        int Slot,int Pool,int Cib,int Bitmap,FreeQueue Internal,FreeQueue Main,
        int Free,bool[] Held,ulong[] Deferred)
    {
        internal int First=>Pool+6;
        internal int PoolMap=>Pool-16;
    }

    // Require exactly the four known ephemeral objects. Their order and
    // positions are determined by the selected checkpoint map.
    Allocation InspectAllocation(SpacePool pool)
    {
        ulong xid=Checkpoint.Xid;
        var nx=Page((int)Checkpoint.Block);
        int descriptors=(int)nx.U32(104),data=(int)nx.U32(108);
        Need(nx.U64(112)==1 && descriptors>=8 && descriptors%2==0 && nx.U32(140)==2 &&
            nx.U64(120)==(ulong)(descriptors+1) && data>=12 && nx.U32(148)==4 &&
            pool.MapStart==1+descriptors+data && pool.MapEnd==pool.Start && pool.End==pool.Start+6 &&
            pool.End<BlockCount && pool.Length==B,"noncontiguous or unsupported space layout");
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
            sm.U32(40)==126 && sm.U32(44)==507 && sm.U64(48)==(ulong)BlockCount &&
            sm.U64(56)==1 && sm.U32(64)==1 && sm.U32(68)==0 &&
            !sm[84..128].ContainsAnyExcept((byte)0) && sm.U32(128)==sm.U32(80)+8 &&
            !sm[132..144].ContainsAnyExcept((byte)0) && !sm[184..200].ContainsAnyExcept((byte)0) &&
            !sm[280..320].ContainsAnyExcept((byte)0),"single device space manager");
        if(sm.U32(144)==1)
            Need(sm.U32(340)==2520 && !sm[344..2520].ContainsAnyExcept((byte)0),"active allocation zones");
        int internalRoot=Take(sm.U64(208),0x80000002,9),mainRoot=Take(sm.U64(248),0x80000002,9);
        int start=(int)pool.Start,first=(int)pool.End;
        var ip=ImageTree.DecodeQueue(Page(internalRoot),sm[200..240],sm.U64(208),xid,start,first);
        var main=ImageTree.DecodeQueue(Page(mainRoot),sm[240..280],sm.U64(248),xid,first,BlockCount);

        int slot=PoolSlot(sm,pool,xid);
        int cib=Address(sm.U64(pool.TopOffset));
        Need(cib>=start && cib<first,"chunk index address");
        var info=Page(cib);
        Blocks.Verify(info,0x40000007,xid,(ulong)cib);
        int bitmap=Address(info.U64(64));
        Need(info.U64(16)==xid && info.U32(28)==0 && info.U32(32)==0 && info.U32(36)==1 &&
            info.U64(40)==xid && info.U64(48)==0 && info.U32(56)==BlockCount &&
            info.U32(60)==sm.U64(72) && !info[72..].ContainsAnyExcept((byte)0) &&
            bitmap!=cib && bitmap>=start && bitmap<first,"chunk index record");
        var internalBits=new bool[6];
        internalBits[cib-start]=internalBits[bitmap-start]=true;
        foreach(var run in ip.Runs)Hold(internalBits,run.Start-start,run.Count);
        CompareBits(internalBits,Page(slot));

        var held=new bool[BlockCount];
        var deferred=new ulong[BlockCount];
        Hold(held,0,first);
        foreach(int at in objects)Hold(held,at,1);
        foreach(var row in References.Records)
        {
            ReadOnlySpan<byte> k=row.Key,v=row.Value;
            Hold(held,(int)(k.U64(0)&Mask),(int)(v.U64(0)&Mask));
        }
        foreach(var run in main.Runs)
        {
            Hold(held,run.Start,run.Count);
            deferred.AsSpan(run.Start,run.Count).Fill(run.Xid);
        }
        int free=held.Count(b=>!b);
        Need((ulong)free==sm.U64(72),"unexplained allocation total");
        CompareBits(held,Page(bitmap));
        return new(map,manager,reaper,internalRoot,mainRoot,slot,start,cib,bitmap,ip,main,free,held,deferred);
    }

    static void Hold(bool[] used,int first,int count)
    {
        var range=used.AsSpan(first,count);
        Need(!range.Contains(true),"conflicting block ownership");
        range.Fill(true);
    }

    static void CompareBits(bool[] held,ReadOnlySpan<byte> bits)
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

    void CheckTransition(ExistingVolume old)
    {
        var current=allocation;
        var last=old.allocation;
        ulong xid=Checkpoint.Xid;
        var nx=Page((int)Checkpoint.Block);
        var before=Page((int)old.Checkpoint.Block);
        Need(old.Checkpoint.Xid+1==xid && old.Volume.Id==Volume.Id && old.Volume.Uuid==Volume.Uuid &&
            old.Volume.RootId==Volume.RootId && old.Names==Names && last.Pool==current.Pool &&
            before.U64(88)<=nx.U64(88) && before.U32(128)==nx.U32(136) &&
            before.U32(132)==nx.U32(144) && last.Slot!=current.Slot &&
            last.Internal.Oid==current.Internal.Oid && last.Main.Oid==current.Main.Oid,
            "nonconsecutive or incompatible predecessor");
        CheckRetainedData(old);
        foreach(int index in new[]{last.Cib,last.Bitmap})
            Need(current.Internal.Runs.Any(r=>r.Xid==xid && r.Start<=index && r.Start+r.Count>index),
                "unprotected predecessor pool");
        for(int i=current.First;i<BlockCount;i++)
        {
            bool active=last.Held[i] && last.Deferred[i]==0;
            bool live=current.Held[i] && current.Deferred[i]==0;
            if(active)
                Need(live?old.objects.Contains(i)==objects.Contains(i):current.Deferred[i]==xid,
                    "predecessor page reused or unprotected");
            else if(last.Deferred[i]!=0)
                Need(!live && (current.Deferred[i]==0 || current.Deferred[i]==last.Deferred[i]),
                    "deferred block reused or relabeled");
        }
    }
}

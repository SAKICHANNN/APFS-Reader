using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

// Never merge stages. Flush Retired before reusing its internal pool,
// then publish payload, objects and space before Map, Checkpoint and Clean.
internal sealed record ChunkRingPages(SortedDictionary<int,byte[]> Retired,
    SortedDictionary<int,byte[]> Map,SortedDictionary<int,byte[]> Checkpoint,
    SortedDictionary<int,byte[]> Clean);

internal static partial class ChunkRing
{
    const int B=ChunkLayout.BlockSize;
    readonly record struct State(Guid Container,Guid Volume,ulong NextOid,ulong CleanCount);

    // Read the predecessor descriptor area and the main objects of all
    // visible versions, including the new revision. The caller binds the
    // immutable source, history and payloads and separately verifies space.
    internal static ChunkRingPages Build(ChunkLayout layout,Func<int,byte[]> read,
        IReadOnlyList<ChunkFrame> history,ulong nextOid)
    {
        var frames=Capture(layout,history);
        Need(frames.Length>=2,"missing predecessor");
        var prior=Check(layout,read,frames.AsSpan(0,frames.Length-1));
        var current=frames[^1];
        long xid=current.Xid;
        int map=layout.Map(xid),nx=layout.Nx(xid);
        var body=Inspect(layout,read,current,nextOid);
        Need(body.Volume==prior.Volume && body.BaseOid==prior.NextOid,"volume identity or OID discontinuity");
        ulong count=Add(prior.CleanCount,body.Seals);
        var checkpoint=Super(layout,current,prior.Container,nextOid,count);
        var clean=Super(layout,current,prior.Container,nextOid,Add(count,1));
        SortedDictionary<int,byte[]> retired=[];
        if(xid>=4)
        {
            int oldest=layout.Nx(xid-3);
            Need(oldest!=map && oldest!=nx,"retirement overlaps new descriptor");
            retired.Add(oldest,new byte[B]);
        }
        for(int i=1;i<=Math.Min(2,xid-1);i++)
        {
            int oldMap=layout.Map(xid-i),oldNx=layout.Nx(xid-i);
            Need(map!=oldMap && map!=oldNx && nx!=oldMap && nx!=oldNx &&
                !retired.ContainsKey(oldMap) && !retired.ContainsKey(oldNx),"retained descriptor collision");
        }
        return new(retired,new(){{map,Mapping(layout,xid)}},new(){{nx,checkpoint}},new(){{0,clean}});
    }

    internal static void Verify(ChunkLayout layout,Func<int,byte[]> read,IReadOnlyList<ChunkFrame> history)
        =>Check(layout,read,Capture(layout,history));

    static ChunkFrame[] Capture(ChunkLayout g,IReadOnlyList<ChunkFrame> history)
    {
        ArgumentNullException.ThrowIfNull(g);
        ArgumentNullException.ThrowIfNull(history);
        int count=history.Count;
        Need(count is >=1 and <=8,"history length");
        var result=new ChunkFrame[count];
        for(int i=0;i<count;i++)result[i]=history[i];
        long latest=result[^1].Xid;
        Need(count==Math.Min(latest,8),"incomplete history");
        for(int i=0;i<count;i++)
        {
            var f=result[i];
            Need(f.Xid==latest-(count-1-i),"history gap");
            if(f.Xid==1)Need(f.Start==g.Catalog && f.End==g.First,"initial main range");
            else Need(f.Start==g.VolumeStart(f.Xid) && f.End>=f.Start+7 && f.End<=f.Start+g.VolumeWidth,
                "invalid main slot");
        }
        return result;
    }

    static State Check(ChunkLayout g,Func<int,byte[]> read,ReadOnlySpan<ChunkFrame> frames)
    {
        ArgumentNullException.ThrowIfNull(read);
        long last=frames[^1].Xid;
        g.ValidateInitialPage(g.Snapshot,Read(read,g.Snapshot));
        var zero=Read(read,0);
        var uuid=new Guid(zero.AsSpan(72,16),true);
        Need(uuid!=Guid.Empty,"container identity");

        // Most recent use determines the role of each descriptor. After an
        // odd wrap a former NX slot can host a map, or vice versa. A retired
        // NX is zero, but an old map survives until actually overwritten.
        var assigned=new bool[g.DataStart];
        for(int age=0;age<Math.Min(g.DescriptorCount,last);age++)
        {
            long xid=last-age;
            int map=g.Map(xid),nx=g.Nx(xid);
            if(!assigned[map])
            {
                Need(Read(read,map).AsSpan().SequenceEqual(Mapping(g,xid)),"checkpoint map bytes");
                assigned[map]=true;
            }
            if(age<3)assigned[nx]=true;
            else if(!assigned[nx])
            {
                Need(!Read(read,nx).AsSpan().ContainsAnyExcept((byte)0),"retired NX still present");
                assigned[nx]=true;
            }
        }
        for(int n=g.DescriptorStart;n<g.DataStart;n++)
            if(!assigned[n])Need(!Read(read,n).AsSpan().ContainsAnyExcept((byte)0),"occupied spare descriptor");

        State? prior=null;
        foreach(var f in frames[Math.Max(0,frames.Length-3)..])
        {
            var nx=Read(read,g.Nx(f.Xid));
            ulong next=U64(nx,88),count=U64(nx,984);
            var body=Inspect(g,read,f,next);
            Need(nx.AsSpan().SequenceEqual(Super(g,f,uuid,next,count)),"NX identity, layout or checksum");
            if(f.Xid==1)Need(next==1030 && count==0,"initial high water or checksum count");
            else if(prior is {} old)
            {
                Need(old.Volume==body.Volume && old.NextOid==body.BaseOid,"volume or OID chain");
                Need(count==Add(old.CleanCount,body.Seals),"checkpoint checksum counter");
            }
            else
            {
                // The oldest selectable NX no longer has its predecessor.
                // Check absolute feasibility independently of inter-NX
                // increments. A commit seals >=7 main pages, the CIBs,
                // four ring objects, map, NX and clean block zero. Every
                // non-root catalog page also consumes one new virtual ID.
                UInt128 commits=(ulong)(f.Xid-1);
                UInt128 extra=next-1030;
                UInt128 low=commits*(uint)(14+g.Cibs)+extra;
                UInt128 high=commits*(uint)(g.VolumeWidth+7+g.Cibs);
                UInt128 cleanCount=(UInt128)count+1;
                Need(count>=body.Seals && low<=cleanCount && cleanCount<=high,
                    "impossible historical checksum count");
            }
            ulong clean=f.Xid==1?0:Add(count,1);
            if(f.Xid==last)Need(zero.AsSpan().SequenceEqual(Super(g,f,uuid,next,clean)),"unclean block zero");
            prior=new(uuid,body.Volume,next,clean);
        }
        return prior!.Value;
    }

    // Apple File System Reference (2020-06-22), pp. 27–32 and 40–42.
    static byte[] Mapping(ChunkLayout g,long xid)
    {
        var p=new byte[B];
        W64(p,8,(ulong)g.Map(xid));W64(p,16,(ulong)xid);W32(p,24,0x4000000c);
        W32(p,32,1);W32(p,36,4);
        ReadOnlySpan<ulong> ids=[1025,1024,1028,1029];
        ReadOnlySpan<uint> types=[0x80000011,0x80000005,0x80000002,0x80000002];
        for(int i=0;i<4;i++)
        {
            int at=40+40*i;
            WriteUInt32LittleEndian(p.AsSpan(at),types[i]);
            W32(p,at+4,i<2?0:9);W32(p,at+8,B);
            W64(p,at+24,ids[i]);W64(p,at+32,(ulong)(g.Data(xid)+i));
        }
        return Seal(p);
    }

    static byte[] Super(ChunkLayout g,ChunkFrame f,Guid uuid,ulong next,ulong seals)
    {
        long xid=f.Xid;
        var p=new byte[B];
        W64(p,8,1);W64(p,16,(ulong)xid);
        WriteUInt32LittleEndian(p.AsSpan(24),0x80000001);
        "NXSB"u8.CopyTo(p.AsSpan(32));
        W32(p,36,B);W64(p,40,(ulong)g.Blocks);W64(p,64,2);
        Need(uuid.TryWriteBytes(p.AsSpan(72,16),true,out int n) && n==16,"UUID");
        W64(p,88,next);W64(p,96,(ulong)xid+1);
        W32(p,104,g.DescriptorCount);W32(p,108,g.DataCount);
        W64(p,112,(ulong)g.DescriptorStart);W64(p,120,(ulong)g.DataStart);
        W32(p,128,g.DescriptorNext(xid));W32(p,132,g.DataNext(xid));
        W32(p,136,g.Map(xid)-g.DescriptorStart);W32(p,140,2);
        W32(p,144,g.Data(xid)-g.DataStart);W32(p,148,4);
        W64(p,152,1024);W64(p,160,(ulong)(f.End-1));W64(p,168,1025);
        W32(p,180,g.MaxVolumes);W64(p,184,1026);
        W64(p,984,seals);W64(p,1312,((ulong)g.MinEphemeral<<32)|(4UL<<16)|1);
        return Seal(p);
    }

    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("APFS checkpoint ring: "+reason);
    }

    static byte[] Read(Func<int,byte[]> read,int n)
    {
        var p=read(n);
        if(p is not {Length:B})throw new InvalidDataException("Short APFS checkpoint page.");
        return p.ToArray();
    }
    static ulong Add(ulong a,ulong b)
    {
        Need(a<=ulong.MaxValue-b,"checksum count overflow");
        return a+b;
    }
    static ulong U64(byte[] b,int at)=>ReadUInt64LittleEndian(b.AsSpan(at));
    static uint U32(byte[] b,int at)=>ReadUInt32LittleEndian(b.AsSpan(at));
    static void W32(byte[] b,int at,int v)=>WriteUInt32LittleEndian(b.AsSpan(at),checked((uint)v));
    static void W64(byte[] b,int at,ulong v)=>WriteUInt64LittleEndian(b.AsSpan(at),v);

    static byte[] Seal(byte[] page)
    {
        const ulong mod=uint.MaxValue;
        ulong a=0,b=0;
        for(int i=8;i<B;i+=4)
        {
            a+=U32(page,i);
            b+=a;
        }
        ulong low=mod-(a+b)%mod;
        W64(page,0,low|((mod-(a+low)%mod)<<32));
        return page;
    }
}

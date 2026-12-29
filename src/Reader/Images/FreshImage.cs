using Apfs.Core;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Images;

// A fresh single-volume filesystem. No device, FileStream or existing disk
// image is an input to this planner. A data provider must remain pinned to
// the same revision and fill exactly the requested bytes for the whole pass.
internal delegate int FreshRead(ulong id,long offset,Span<byte> dest);

internal sealed partial class FreshImage:ISource
{
    const int Block=4096,Chunk=Block*8,ChunksPerCib=(Block-40)/32;
    const uint Physical=0x40000000,Ephemeral=0x80000000;
    const ulong Xid=1,SpaceId=1024,ReaperId=1025,VolumeId=1026,CatalogId=1027,
        InternalQueue=1028,MainQueue=1029,FirstNodeId=1030;
    const int MaxItems=100000;
    static readonly UTF8Encoding Strict=new(false,true);
    readonly SortedDictionary<int,byte[]> pages=[];
    readonly record struct Range(long Start,ulong Id,long Length);
    readonly List<Range> bodies=[];
    readonly FreshRead read;
    readonly ulong created;
    readonly Guid container,volume;
    readonly Geometry geometry;
    readonly int blocks,chunks,cibs,pool,first;
    int cursor;
    bool disposed;

    public long Length=>(long)blocks*Block;
    internal long UsedBytes=>(long)cursor*Block;
    internal Guid ContainerId=>container;
    internal Guid VolumeUuid=>volume;
    internal ulong Created=>created;
    internal int MetadataPages=>pages.Count;

    // Fixed profiles. Queue limits and checkpoint geometry were measured on
    // empty reference volumes. No interpolation between unsupported sizes.
    readonly record struct Geometry(int DescriptorCount,int DataCount,int PoolQueueLimit,int MainQueueLimit)
    {
        internal int Data=>1+DescriptorCount;
        internal int PoolMap=>Data+DataCount;
        internal int MinEphemeral=>Math.Min(8,MainQueueLimit);
    }
    static Geometry Profile(int mib)=>mib switch
    {
        4 or 16=>new(8,52,1,1),
        64=>new(8,160,1,4),
        128=>new(8,304,1,8),
        192=>new(8,316,1,11),
        512=>new(12,388,1,29),
        1024=>new(20,992,1,116),
        4096=>new(35,4112,1,512),
        16384=>new(98,10256,1,512),
        65536=>new(280,27672,3,512),
        _=>throw new ArgumentOutOfRangeException(nameof(mib),"请选择本程序支持的 APFS 镜像容量。")
    };
    internal FreshImage(int mib,Guid container,Guid volume,string label,ulong created,
        IEnumerable<FreshItem> entries,FreshRead read)
        :this(mib,container,volume,label,created,entries,read,false){}

    FreshImage(int mib,Guid container,Guid volume,string label,ulong created,
        IEnumerable<FreshItem> entries,FreshRead read,bool tryLarger)
    {
        this.tryLarger=tryLarger;
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(entries);
        geometry=Profile(mib);
        Check(container!=Guid.Empty && volume!=Guid.Empty && container!=volume,"容器或卷标识无效");
        Check(created is >0 and <=long.MaxValue,"卷创建时间超出范围");
        Check(!string.IsNullOrWhiteSpace(label) && label.Length<=255 && !label.Any(char.IsControl) &&
            !label.Contains('/') && !label.Contains(':') && Strict.GetByteCount(label)<=255,"卷标无效或过长");
        this.read=read;
        this.container=container;
        this.volume=volume;
        this.created=created;
        blocks=mib*(1048576/Block);
        chunks=(blocks+Chunk-1)/Chunk;
        cibs=(chunks+ChunksPerCib-1)/ChunksPerCib;
        pool=geometry.PoolMap+16; // space manager bitmap version slots
        first=pool+3*(chunks+cibs);
        Check(first<blocks && first<Chunk && cibs<=5,"卷容量与块布局不符");
        var set=entries.Take(MaxItems+1).ToArray();
        Check(set.Length<=MaxItems && set.All(e=>e!=null),"目录清单有缺失或超过 10 万项");
        var records=FreshCatalog.Build(set,(ulong)first,created,standalone:true);
        RequireRoom(records.DataBlocks<(ulong)(blocks-first));
        cursor=first;
        foreach(var file in set.Where(e=>!e.Folder && e.Length>0).OrderBy(e=>e.Id))
        {
            Check(records.DataStarts[file.Id]==(ulong)cursor,"文件数据区不连续");
            bodies.Add(new((long)cursor*Block,file.Id,file.Length));
            Reserve(checked((int)((file.Length+Block-1)/Block)));
        }
        Check((ulong)(cursor-first)==records.DataBlocks && records.DataStarts.Count==bodies.Count,
            "文件数据块数量不符");

        var catalog=ImageTree.Plan(ImageTreeKind.Catalog,records.Records,standalone:true);
        var physical=Reserve(catalog.PageCount);
        var ids=Enumerable.Range(0,catalog.PageCount)
            .Select(i=>i==0?CatalogId:FirstNodeId+(ulong)(i-1)).ToArray();
        WriteNodes(catalog,physical,ids);
        int extents=PhysicalTree(ImageTreeKind.ExtentRef,records.Extents);
        int snapshots=SnapshotRoot();
        int map=ObjectMap(ids.Select((id,i)=>Mapping(id,physical+i)),false);
        int owned=cursor-first;
        int header=Volume(label,owned,map,extents,snapshots,records);
        int volumes=ObjectMap([Mapping(VolumeId,header)],true);
        RequireRoom(blocks-cursor>=Math.Max(16,blocks/100));
        Space();
        Checkpoint(volumes,FirstNodeId+(ulong)catalog.PageCount-1);
        Check(pages.Keys.All(i=>i>=0 && i<cursor && (i<first || i>=physical)) &&
            pages.Keys.Count(i=>i>=physical)==cursor-physical,"索引块范围不符");
    }

    static void Check(bool valid,string why)
    {
        if(!valid)throw new InvalidDataException($"无法确认 APFS 镜像结构（{why}）。请保留原文件。");
    }
    void RequireRoom(bool valid)
    {
        if(!valid && tryLarger)throw new NeedsSpace();
        if(!valid)throw new InvalidDataException($"新镜像容量不足（{Length>>20} MiB）。文件、目录和预留空间需要更多容量。"+
            "请选择更大的镜像容量。若已达到上限，请保留原镜像和工作区，分批复制文件。");
    }
    int Reserve(int count)
    {
        Check(count>0,"分配块数无效");
        RequireRoom(count<=blocks-cursor);
        int start=cursor;
        cursor+=count;
        return start;
    }
    static void W16(byte[] p,int i,int v)=>WriteUInt16LittleEndian(p.AsSpan(i),checked((ushort)v));
    static void W32(byte[] p,int i,uint v)=>WriteUInt32LittleEndian(p.AsSpan(i),v);
    static void W64(byte[] p,int i,ulong v)=>WriteUInt64LittleEndian(p.AsSpan(i),v);
    static void Id(byte[] p,int i,Guid value)
        =>Check(value.TryWriteBytes(p.AsSpan(i,16),bigEndian:true,out int n) && n==16,"无法写入卷标识");
    static byte[] Object(ulong id,uint type,uint subtype=0)
    {
        byte[] p=new byte[Block];
        W64(p,8,id);W64(p,16,Xid);W32(p,24,type);W32(p,28,subtype);
        return p;
    }
    void Put(int position,byte[] p)
    {
        Check(p.Length==Block && position>=0 && position<cursor && pages.TryAdd(position,p),"索引块越界或重叠");
    }
    void Seal(int position,byte[] p)
    {
        const ulong mod=uint.MaxValue;
        ulong a=0,b=0;
        for(int at=8;at<Block;at+=4)
        {
            a+=ReadUInt32LittleEndian(p.AsSpan(at));
            b+=a;
        }
        ulong lo=mod-(a+b)%mod,hi=mod-(a+lo)%mod;
        W64(p,0,lo|(hi<<32));
        Put(position,p);
    }
    void WriteNodes(ImageTree tree,int firstAddress,ulong[] ids)
    {
        var nodes=tree.Encode(Xid,ids);
        for(int i=0;i<ids.Length;i++)Put(firstAddress+i,nodes[ids[i]]);
    }
    int PhysicalTree(ImageTreeKind kind,IEnumerable<ImageTreeRecord> rows)
    {
        var plan=ImageTree.Plan(kind,rows);
        int address=Reserve(plan.PageCount);
        WriteNodes(plan,address,Enumerable.Range(address,plan.PageCount).Select(i=>(ulong)i).ToArray());
        return address;
    }
    static ImageTreeRecord Mapping(ulong id,int address)
    {
        byte[] k=new byte[16],v=new byte[16];
        W64(k,0,id);W64(k,8,Xid);
        W32(v,4,Block);W64(v,8,(ulong)address);
        return new(k,v);
    }
    int ObjectMap(IEnumerable<ImageTreeRecord> entries,bool manual)
    {
        int root=PhysicalTree(ImageTreeKind.ObjectMap,entries);
        int address=Reserve(1);
        var p=Object((ulong)address,Physical|11);
        W32(p,32,manual?1u:0);
        W32(p,40,Physical|2);W32(p,44,Physical|2);
        W64(p,48,(ulong)root);
        Seal(address,p);
        return address;
    }
    int SnapshotRoot()
    {
        int address=Reserve(1);
        var p=Object((ulong)address,Physical|2,16);
        EmptyTree(p,false);
        Seal(address,p);
        return address;
    }

    // Empty snapshot metadata and free queue trees reserve a real TOC.
    static void EmptyTree(byte[] p,bool queue)
    {
        int table=queue?576:128;
        W16(p,32,queue?7:3);W16(p,42,table);W16(p,46,Block-40-56-table);
        W16(p,48,ushort.MaxValue);W16(p,52,ushort.MaxValue);
        W32(p,4056,queue?0x0cu:0x50u);W32(p,4060,Block);
        if(queue)
        {
            W32(p,4064,16);W32(p,4068,8);
            W32(p,4072,16);W32(p,4076,8);
        }
        W64(p,4088,1);
    }
}

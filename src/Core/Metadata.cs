using static Apfs.Core.Bytes;
namespace Apfs.Core;

public sealed record Notice(string Code, int Count, string Detail);
// Counts for the two reads are per-pass byte offsets. The local index
// checks that follow have different units and must not restart the read bar.
public enum PartitionScanStage { None, FirstRead, ConfirmRead, CheckIndex, SaveIndex }

public sealed record ScanProgress(string Step, long Count, long? Total=null, bool PercentOnly=false)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public PartitionScanStage PartitionStage {get;init;}
    public static ScanProgress Fraction(string step,double fraction)=>
        new(step,(long)(Math.Clamp(fraction,0,1)*1_000_000),1_000_000,true);
}

/// Diagnostics hold a count and representative example per cause, never an unbounded error log.
public sealed class ScanLog
{
    readonly Dictionary<string,Notice> items = [];
    public IReadOnlyList<Notice> Notices => items.Values.ToList();
    public int Count(string code) => items.GetValueOrDefault(code)?.Count ?? 0;
    public bool Partial {get; private set;}
    public bool IsEmpty => items.Count==0;
    internal void Add(string code, string message, bool partial=true, int count=1)
    {
        if (count<=0) return;
        Partial |= partial;
        if(items.TryGetValue(code,out var status)) items[code]=status with { Count=checked(status.Count+count) };
        else items.Add(code,new(code,count,message));
    }
    internal ScanLog Clone()
    {
        var other=new ScanLog { Partial=Partial };
        foreach(var (k,v) in items) other.items.Add(k,v);
        return other;
    }
}

internal sealed class Blocks
{
    public ISource Source {get;}
    public int Size {get;}
    public long Count {get;}
    public long Capacity=>Math.Min(Source.Length,checked(Count*Size));
    internal HashSet<long> IndexBlocks {get;}=[0];
    internal SpacePool? Pool {get;set;}
    // Each catalog fork owns its own policy, even for two views of the same volume.
    internal SpaceAccess Access {get;}=new();
    long checkpointStart,checkpointEnd,descriptorStart,descriptorEnd;
    // Both regions belong to APFS even where the selected version does not
    // currently use them. Use fixed-size bounds, never one allocation per block.
    internal void ProtectCheckpoints(ReadOnlySpan<byte> nx)
    {
        long desc=nx.I64(112),data=nx.I64(120);
        uint descBlocks=nx.U32(104),dataBlocks=nx.U32(108);
        Need(((descBlocks|dataBlocks)&0x80000000)==0,"暂不支持非连续的检查点区域。");
        Need(descBlocks>=2 && dataBlocks>0 && desc>0 && data>0 && desc<=Count-descBlocks &&
            data<=Count-dataBlocks && (desc+descBlocks<=data || data+dataBlocks<=desc),
            "检查点区域越界或相互重叠。");
        descriptorStart=desc;descriptorEnd=desc+descBlocks;
        checkpointStart=data;checkpointEnd=data+dataBlocks;
    }
    internal bool Reserved(long start,long end)=>start<checkpointEnd && end>checkpointStart ||
        start<descriptorEnd && end>descriptorStart;
    internal (long First,long End)[] Reservations()=>[(0,1),(descriptorStart,descriptorEnd),(checkpointStart,checkpointEnd)];
    internal Blocks(ISource source, int size, long count)
    {
        Need(size is >=4096 and <=65536 && (size&(size-1))==0,"APFS 块大小无效。");
        Need(count>0 && count<=long.MaxValue/size &&
            (count<=source.Length/size || (source.Length%size!=0 && count==source.Length/size+1)),
            "容器长度超出可读的镜像或分区。");
        Source=source;
        Size=size;
        Count=count;
    }
    internal Blocks Fork()
    {
        var copy=new Blocks(Source,Size,Count){checkpointStart=checkpointStart,checkpointEnd=checkpointEnd,
            descriptorStart=descriptorStart,descriptorEnd=descriptorEnd,Pool=Pool};
        copy.IndexBlocks.UnionWith(IndexBlocks);
        return copy;
    }
    internal byte[] Raw(long addr)
    {
        Need(addr>=0 && addr<Count,"块号越界。");
        var page=GC.AllocateUninitializedArray<byte>(Size);
        Source.Read(checked(addr*Size),page);
        return page;
    }
    internal byte[] Object(long addr,uint type,ulong xid,ulong? oid=null)
    {
        Need(addr>0,"对象物理块不能为零。");
        IndexBlocks.Add(addr);
        var data=Raw(addr);
        Verify(data,type,xid,oid??(ulong)addr);
        return data;
    }
    internal static void Verify(ReadOnlySpan<byte> b,uint type,ulong xid,ulong oid)
    {
        Need(Valid(b),"APFS 元数据校验和不符。");
        Need(b.U32(24)==type && b.U64(8)==oid && b.U64(16)>0 && b.U64(16)<=xid,"APFS 元数据标识、种类或版本不符。");
    }
}

internal readonly record struct RangeItem(int K,int KL,int V,int VL);
internal sealed class TreePage
{
    readonly ReadOnlyMemory<byte> data;
    readonly RangeItem[] items;
    public int Level { get; }
    public bool Leaf => Level==0;
    public int Count => items.Length;
    public long TotalNodes { get; }
    public long TotalKeys { get; }
    public ulong Xid {get;}
    public long Block {get;}
    public ReadOnlySpan<byte> Key(int index) => data.Span.Slice(items[index].K,items[index].KL);
    public ReadOnlySpan<byte> Value(int index) => data.Span.Slice(items[index].V,items[index].VL);
    byte[]? fingerprint;
    internal Embedded EmbeddedAttributeAt(int index)
    {
        const int skip=4;
        var range=items[index];
        Need(skip<=range.VL && Value(index).U16(2)==range.VL-skip,"属性偏移超出记录。");
        fingerprint??=System.Security.Cryptography.SHA256.HashData(data.Span);
        return new Embedded(Block,data.Length,range.V+skip,range.VL-skip,fingerprint)
            {PlainAttribute=Value(index).U16(0)==2};
    }
    public TreePage(ReadOnlyMemory<byte> raw, long block, bool root, bool map, int? expectedLevel=null,uint? subtype=null)
    {
        data=raw;
        Block=block;
        ReadOnlySpan<byte> b=data.Span;
        Xid=b.U64(16);
        int flags=b.U16(32);
        Level=b.U16(34);
        int count=checked((int)b.U32(36));
        int width=map ? 4 : 8;
        int leafValue=map ? 16 : 0;
        Need(b.U32(28)==(subtype??(map?11U:14U)) && (flags&7)==((root?1:0)|(Leaf?2:0)|(map?4:0)) &&
             (flags&~0x8007)==0 && Level<=24 && (expectedLevel==null||expectedLevel==Level),"APFS 树节点类型或深度异常。");
        int footer=root ? 40 : 0;
        int keyBase=56+b.U16(40)+b.U16(42), end=b.Length-footer;
        int table=56+b.U16(40);
        Need(count>=0 && count<=b.U16(42)/width && keyBase<=end && (count>0||root&&Leaf),"APFS 节点条目表异常。");
        if(root)
        {
            Need(b.U32(end+4)==b.Length && b.U32(end+8)==(map?16u:0) &&
                 b.U32(end+12)==leafValue,"APFS 树节点大小或条目长度异常。");
            TotalKeys=b.I64(end+24);
            TotalNodes=b.I64(end+32);
            Need(TotalNodes>0 && TotalKeys>=0,"树统计信息无效。");
        }
        items=new RangeItem[count];
        Span<byte> used=b.Length<=8192?stackalloc byte[b.Length]:new byte[b.Length];
        used.Clear();
        int highKey=keyBase,lowValue=end;
        for(int i=0;i<count;i++)
        {
            int p=table+i*width;
            int k=keyBase+b.U16(p),v=end-b.U16(p+(map?2:4));
            int kl=map?16:b.U16(p+2),vl=map?(Leaf?leafValue:8):b.U16(p+6);
            Need(kl>=8 && vl>0 && (Leaf||vl==8) && k<=end-kl && v>=keyBase && v<=end-vl,"树记录地址越界。");
            Need(!used.Slice(k,kl).ContainsAnyExcept((byte)0) && !used.Slice(v,vl).ContainsAnyExcept((byte)0),
                "多条记录共用同一字节范围。");
            used.Slice(k,kl).Fill(1);
            used.Slice(v,vl).Fill(1);
            highKey=Math.Max(k+kl,highKey);lowValue=Math.Min(v,lowValue);
            items[i]=new(k,kl,v,vl);
        }
        Need(highKey<=lowValue,"节点的键和值发生重叠。");
    }
}

internal readonly record struct Location(ulong Xid,long Block,uint Flags,uint Length)
{
    public bool Deleted => (Flags&1)!=0;
}
internal sealed class ObjectMap
{
    const int MaxRecords=4_000_000,MaxPages=250_000;
    readonly Dictionary<ulong,Location> byId=new();
    readonly HashSet<long> visited=[];
    readonly List<((ulong Object,ulong Xid) From,(ulong Object,ulong Xid)? To)> holes=[];
    readonly Blocks disk;
    readonly ScanLog log;
    readonly ulong version;
    readonly CancellationToken cancel;
    readonly IProgress<ScanProgress>? progress;
    long keys;
    public int Count => byId.Count;
    public int Pages => visited.Count;

    public ObjectMap(Blocks disk,long address,ulong version,ScanLog log,CancellationToken cancel,IProgress<ScanProgress>? progress,ulong? viewXid=null)
    {
        this.disk=disk;this.version=viewXid??version;this.log=log;this.cancel=cancel;this.progress=progress;
        Need(this.version<=version,"不能读取未来版本。");
        ReadOnlySpan<byte> map=disk.Object(address,0x4000000b,version);
        Need(map.U32(40)==0x40000002,"对象映射表不是物理 B 树。");
        Need((map.U32(32)&(2u|4u|8u))==0 && map.U64(72)==0 && map.U64(80)==0,"卷处于加密转换或回退过程中。");
        long root=map.I64(48);
        TreePage r=Walk(root,null,null,null,map.U64(16));
        if(keys!=r.TotalKeys || visited.Count!=r.TotalNodes)
            log.Add("map.count",$"对象映射表不完整，读到 {keys:N0} 条，树头记录 {r.TotalKeys:N0} 条。");
    }

    internal ObjectMap(Blocks disk,IDictionary<ulong,Location> entries)
    {
        this.disk=disk;log=new();
        foreach(var e in entries)byId.Add(e.Key,e.Value);
    }
    static (ulong Object,ulong Xid) Pair(ReadOnlySpan<byte> key)=>(key.U64(0),key.U64(8));
    TreePage Walk(long address, int? level,(ulong Object,ulong Xid)? from,(ulong Object,ulong Xid)? to,ulong upper)
    {
        cancel.ThrowIfCancellationRequested();
        // Budget exhaustion applies to the whole scan. Never turn it into
        // an unreadable branch or a reason to try an older checkpoint.
        if(visited.Count>=MaxPages && !visited.Contains(address))
            throw new NotSupportedException($"对象映射超过 {MaxPages:N0} 页的检查上限，已停止读取。");
        Need(visited.Add(address),"对象映射表有重复引用或循环。");
        bool root=level is null;
        var data=disk.Object(address,root?0x40000002u:0x40000003u,upper);
        var page=new TreePage(data,address,root,true,level);
        if ((visited.Count&31)==1) progress?.Report(new("读取对象映射",visited.Count));
        for(int i=0;i<page.Count;i++)
        {
            var pair=Pair(page.Key(i));
            Need((i==0 || Pair(page.Key(i-1)).CompareTo(pair)<0) &&
                 (from==null||pair.CompareTo(from.Value)>=0) && (to==null||pair.CompareTo(to.Value)<0),
                 "对象映射键顺序不一致。");
            if (page.Leaf)
            {
                var v=page.Value(i);
                Need(v.U32(0)<=31,"不支持的对象标记。");
            }
        }
        if(page.Leaf)
        {
            if(page.Count>MaxRecords-keys)
                throw new NotSupportedException($"对象映射超过 {MaxRecords:N0} 条记录的检查上限，已停止读取。");
            keys+=page.Count;
            for(int i=0;i<page.Count;i++)
            {
                var pair=Pair(page.Key(i));
                if(pair.Xid>version || byId.TryGetValue(pair.Object,out var old)&&old.Xid>=pair.Xid) continue;
                var v=page.Value(i);
                byId[pair.Object]=new(pair.Xid,v.I64(8),v.U32(0),v.U32(4));
            }
        }
        else for(int i=0;i<page.Count;i++)
        {
            var start=Pair(page.Key(i));
            var stop=i+1<page.Count?Pair(page.Key(i+1)):to;
            long child=page.Value(i).I64(0);
            try{Walk(child,page.Level-1,start,stop,page.Xid);}
            catch(Exception e) when(e is InvalidDataException or OverflowException)
            {
                // A missing key interval could contain a newer version or tombstone.
                holes.Add((start,stop));
                log.Add("map.page",$"对象映射有不可读的分支（块 {child}）。{e.Message}");
            }
        }
        return page;
    }
    public Location Lookup(ulong oid)
    {
        Need(oid!=0 && byId.TryGetValue(oid,out _),"该对象在所选版本中没有映射。");
        var loc=byId[oid];
        Need(!loc.Deleted && loc.Block>0 && loc.Block<disk.Count && loc.Length==disk.Size,"对象已删除或区段无效。");
        Need((loc.Flags&~2u)==0,"对象使用了不支持的加密或记录布局。");
        // Missing intervals are half-open and ordered by (OID,XID). A saved older
        // revision in a lost page cannot shadow a known newer mapping.
        if(holes.Count>0 && loc.Xid<version)
        {
            var until=(oid,version);
            int lo=0,hi=holes.Count;
            while(lo<hi)
            {
                int mid=lo+(hi-lo)/2;
                if(holes[mid].From.CompareTo(until)<=0)lo=mid+1;
                else hi=mid;
            }
            if(lo>0 && (holes[lo-1].To is not { } end || end.CompareTo((oid,loc.Xid+1))>0))
                throw new InvalidDataException("对象可能跨越缺失的映射页，无法确认最新版本。");
        }
        return loc;
    }
}

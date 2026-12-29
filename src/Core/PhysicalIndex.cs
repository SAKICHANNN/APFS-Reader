using static Apfs.Core.Bytes;
namespace Apfs.Core;

public enum AllocationCheck { NoExternalData, NotChecked, Matched, Shared, Conflict, IndexOverlap }

public sealed record AllocationReport(bool Complete,int Pages,int Records,int Matched,int Shared,int Conflicts,
    int Unchecked,string Detail);

/// A second, independent on-volume description of physical file extents.
/// It is not a content checksum. A snapshot chain contains deltas and must
/// never be treated as if its current reference tree were a complete map.
internal sealed class PhysicalIndex
{
    const int MaxPages=131072,MaxEntries=4000000;
    const ulong Mask=(1UL<<60)-1;
    // Apple File System Reference, OWNING_OBJ_ID_UNKNOWN (j_phys_ext_val_t.owning_obj_id).
    const ulong UnknownOwner=~1UL;
    readonly record struct Segment(long First,long End,ulong Owner,int Count);
    readonly record struct Node(long Block,int Level,ulong Upper,long Min,long Max);
    readonly List<Segment> table=[];
    bool complete;
    int pages,matched,shared,conflicts,unknown;
    string detail;
    internal PhysicalIndex(string reason){detail=reason;}
    internal AllocationReport Summary=>new(complete,pages,table.Count,matched,shared,conflicts,unknown,detail);

    public static PhysicalIndex Open(Blocks disk,VolumeHeader volume,ScanLog log,CancellationToken cancel,
        IProgress<ScanProgress>? progress)
    {
        if(volume.Snapshots!=0)return new("该卷有快照，单棵区段树不代表完整的分配记录。");
        if(volume.ExtentTree==0)return new("该卷没有提供独立的区段引用树。");
        var refs=new PhysicalIndex("区段引用索引未通过检查。");
        try
        {
            Need(volume.ExtentTreeType==0x40000002 && volume.ExtentTree>0 && volume.ExtentTree<disk.Count,
                "区段引用树类型或位置不受支持。");
            refs.Load(disk,volume,cancel,progress);
            refs.complete=true;
            refs.detail="已对照同一卷版本的区段引用索引。共享和克隆区段不作独占归属判断。";
        }
        catch(Exception ex)when(ex is InvalidDataException or OverflowException or NotSupportedException)
        {
            // An incomplete secondary index is not negative evidence about
            // the files. Keep the primary tree, but require acknowledgment.
            log.Add("reference.partial","区段引用索引不完整，未使用不完整的归属信息。"+ex.Message);
            refs.table.Clear();
        }
        return refs;
    }
    static long Key(TreePage page,int i)
    {
        var key=page.Key(i);
        Need(key.Length==8 && key.U64(0)>>60==2,"物理区段键无效。");
        return (long)(key.U64(0)&Mask);
    }
    void Load(Blocks disk,VolumeHeader volume,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        cancel.ThrowIfCancellationRequested();
        long addr=volume.ExtentTree;
        var visited=new HashSet<long>{addr};
        var root=new TreePage(disk.Object(addr,0x40000002,volume.Xid),addr,true,false,null,15);
        Need(root.TotalNodes<=MaxPages && root.TotalKeys<=MaxEntries,"区段引用索引太大。");
        void Take(TreePage page,long min,long max,List<Node> next)
        {
            pages++;
            if((pages&31)==1)progress?.Report(new("核对数据块归属",pages,root.TotalNodes));
            long previous=-1;
            for(int i=0;i<page.Count;i++)
            {
                long start=Key(page,i);
                long limit=i+1<page.Count?Key(page,i+1):max;
                Need(start>=min && start>previous && start<limit && limit<=max,"物理区段键顺序或地址无效。");
                previous=start;
                var v=page.Value(i);
                if(page.Leaf)
                {
                    Need(table.Count<root.TotalKeys && v.Length==20 && start>0,"区段引用值不完整。");
                    ulong n=v.U64(0);
                    long size=(long)(n&Mask);
                    int count=unchecked((int)v.U32(16));
                    Need((n>>60)==1 && size>0 && size<=limit-start && count>0,
                        "区段引用包含增量、重叠或异常引用计数。");
                    table.Add(new(start,start+size,v.U64(8),count));
                }
                else
                {
                    long child=v.I64(0);
                    Need(child>0 && child<disk.Count && visited.Count<root.TotalNodes && visited.Add(child),
                        "区段引用树地址异常或存在循环。");
                    disk.IndexBlocks.Add(child);
                    next.Add(new(child,page.Level-1,page.Xid,start,limit));
                }
            }
        }
        var nodes=new List<Node>();
        Take(root,0,disk.Count,nodes);
        while(nodes.Count>0)
        {
            var current=nodes;
            nodes=[];
            current.Sort((a,b)=>a.Block.CompareTo(b.Block));
            for(int j=0;j<current.Count;)
            {
                cancel.ThrowIfCancellationRequested();
                long first=current[j].Block;
                int count=1;
                while(j+count<current.Count && count<1048576/disk.Size && current[j+count].Block==first+count)count++;
                var buffer=GC.AllocateUninitializedArray<byte>(count*disk.Size);
                disk.Source.Read(checked(first*disk.Size),buffer);
                for(int n=0;n<count;n++)
                {
                    Node node=current[j+n];
                    var raw=buffer.AsMemory(n*disk.Size,disk.Size);
                    Blocks.Verify(raw.Span,0x40000003,node.Upper,(ulong)node.Block);
                    Take(new TreePage(raw,node.Block,false,false,node.Level,15),node.Min,node.Max,nodes);
                }
                j+=count;
            }
        }
        Need(table.Count==root.TotalKeys && pages==root.TotalNodes,"物理区段条目或节点数量不符。");
        table.Sort((a,b)=>a.First.CompareTo(b.First));
        for(int i=1;i<table.Count;i++)Need(table[i].First>=table[i-1].End,"分配表存在相互重叠的区段。");
    }

    int At(long block)
    {
        int l=0,h=table.Count;
        while(l<h)
        {
            int m=l+(h-l)/2;
            if(table[m].First<=block)l=m+1;else h=m;
        }
        return l-1;
    }

    internal bool Complete=>complete;
    public AllocationCheck Check(List<Run> spans,int blockSize,ulong streamId,ulong? attributeOwner,bool clone,
        bool record=true,bool sharedStream=false,bool ownershipUnknown=false)
    {
        // Logical sharing must not let an otherwise unrelated physical owner pass.
        bool any=false,disjoint=false,alias=sharedStream,unresolved=ownershipUnknown;
        foreach(var span in spans)
        {
            if(span.Physical==0)continue;
            any=true;
            if(!complete)break;
            long start=span.Physical/blockSize,end=start+span.Count/blockSize;
            int i=At(start);
            while(start<end)
            {
                if(i<0 || i>=table.Count || table[i].First>start || table[i].End<=start)
                {
                    disjoint=true;break;
                }
                var segment=table[i++];
                if(segment.Count>1 || clone)alias=true;
                else if(segment.Owner is 0 or ulong.MaxValue or UnknownOwner || streamId==0)unresolved=true;
                // The reference specifies the xattr record id. Native images
                // also use the xattr's own stream id for large attributes,
                // and converted HFS+ volumes do this for resource forks.
                // Accept only ids present in this specific on-disk record.
                else if(segment.Owner!=streamId && segment.Owner!=attributeOwner)
                {
                    if(record)conflicts++;
                    throw new InvalidDataException("区段引用的归属与文件记录不同。");
                }
                start=segment.End;
            }
            if(disjoint)break;
        }
        if(!any)return AllocationCheck.NoExternalData;
        if(disjoint)
        {
            if(record)conflicts++;
            throw new InvalidDataException("文件区段缺少对应的分配记录。");
        }
        if(!complete || unresolved){if(record)unknown++;return AllocationCheck.NotChecked;}
        if(alias){if(record)shared++;return AllocationCheck.Shared;}
        if(record)matched++;
        return AllocationCheck.Matched;
    }
}

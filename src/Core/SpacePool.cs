using System.Security.Cryptography;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

/// Limit additional metadata reads independently of the container guard checks.
public sealed record SpacePlan(long Chunks,long MaximumBytes,string? Unavailable)
{
    /// Hard limit for allocation metadata. Source identity checks are separate.
    public const long BudgetBytes=512L*1024*1024;
    public bool Supported=>Unavailable==null;
    /// Only for a validated layout whose dense estimate exceeds the default
    /// limit. Actual bitmap demand is unknown until all group indexes pass.
    public bool CanTryWithinBudget {get;internal init;}
}

internal sealed record SpacePool(long MapStart,long MapEnd,long Start,long End,
    long Manager,int Length,byte[] Digest,int Tables,int Groups,int GroupWidth,int TableWidth,
    int TopOffset,int PoolOffset,int PoolPages,SpacePlan Plan)
{
    internal const long Budget=SpacePlan.BudgetBytes;
    const int MaxTrialChunks=262_144;
    internal bool Overlaps(long start,long end)=>
        start<MapEnd && end>MapStart || start<End && end>Start;

    // No lookup through these offsets is permitted until both disjoint
    // reserved regions and all variable array boundaries have been checked.
    internal static SpacePool Parse(ReadOnlySpan<byte> sm,Blocks disk,long manager)
    {
        long chunks=sm.I64(56),groups=sm.U32(64),tables=sm.U32(68);
        long blocks=sm.I64(152),maps=sm.U32(160),reserved=sm.U32(164);
        long first=sm.I64(168),start=sm.I64(176);
        Need(sm.U32(144)<=1 && sm.U32(148)==16 && blocks==checked(3*(chunks+groups+tables)) &&
             maps==1+(blocks-1)/sm.U32(36) && reserved==16*maps && reserved<=ushort.MaxValue,
             "空间管理保留区的规模不受支持。");
        Need(first>0 && start>0 && first<=disk.Count-reserved && start<=disk.Count-blocks &&
             (first+reserved<=start || start+blocks<=first) && !disk.Reserved(first,first+reserved) &&
             !disk.Reserved(start,start+blocks),"空间管理保留区越界或重叠。");
        int header=sm.U32(144)==0?336:checked((int)sm.U32(340));
        Need(header==336 && sm.U32(144)==0 || header>=344 && sm.U32(336)==1 && sm.U32(144)==1,
            "空间管理对象的格式版本不受支持。");
        int size=sm.Length;
        List<(long Start,long End)> ranges=[];
        int Region(uint offset,long items,int width)
        {
            long end=checked(offset+items*width);
            Need(offset>=header && offset%width==0 && end<=size &&
                 !ranges.Any(r=>offset<r.End && end>r.Start),"空间管理对象中的地址表越界、未对齐或重叠。");
            ranges.Add((offset,end));
            return (int)offset;
        }
        int top=Region(sm.U32(80),tables==0?groups:tables,8);
        int versions=Region(sm.U32(324),maps,8);
        int offsets=Region(sm.U32(328),maps,2);
        Region(sm.U32(332),reserved,2);
        var unique=new HashSet<ushort>();
        for(int i=0;i<maps;i++)
        {
            var v=sm.U64(versions+i*8);
            var off=sm.U16(offsets+i*2);
            Need(v<=sm.U64(16) && off<reserved && unique.Add(off),"管理位图的位置或版本无效。");
        }
        long required=checked(size+(maps+tables+groups)*disk.Size);
        long max=checked(required+chunks*disk.Size);
        bool trial=max>Budget && chunks<=MaxTrialChunks && required<=Budget;
        var plan=new SpacePlan(chunks,max,trial?"完整位图估算超过 512 MiB，可选择限额核对。":
            max>Budget?"预计分配表读取超过 512 MiB，已停用此项核对。":null){CanTryWithinBudget=trial};
        return new(first,first+reserved,start,start+blocks,manager,size,SHA256.HashData(sm),
            checked((int)tables),checked((int)groups),checked((int)sm.U32(40)),checked((int)sm.U32(44)),
            top,offsets,checked((int)maps),plan);
    }
}

using static Apfs.Core.Bytes;
namespace Apfs.Core;

/// These counters have different scopes. Container free blocks are shared
/// by all volumes and have no relationship to the driver's write permission.
public sealed record ContainerSpace(ulong Checkpoint,long? FreeBytes,string Detail)
{
    // False also covers a missing or unsupported mapping. Only a fully read
    // object that failed the checkpoint's integrity checks sets this flag.
    public bool ManagerInvalid {get;internal init;}
    internal SpacePool? Pool {get;init;}
    public SpacePlan Plan {get;internal init;}=new(0,0,"当前视图没有可核对的空间分配表。");
}
public sealed record VolumeSpace(long? AllocatedBytes,long? QuotaBytes,long? ReservedBytes,bool Consistent);

public sealed partial record VolumeHeader
{
    public ulong ReservedBlocks {get;private init;}
    public ulong QuotaBlocks {get;private init;}
    public ulong AllocatedBlocks {get;private init;}
    public ushort Role {get;private init;}
    public Guid GroupId {get;private init;}
    public string RoleName=>Role switch
    {
        0=>"普通卷",1=>"系统",2=>"用户",4=>"恢复",8=>"虚拟内存",16=>"预启动",32=>"安装",
        64=>"数据",128=>"基带",192=>"更新",256=>"XART",320=>"硬件",384=>"备份",576=>"企业",
        704=>"登录前",_=>$"其他（0x{Role:X4}）"
    };
    public VolumeSpace Space(int blockSize,long capacity)
    {
        if(blockSize<=0 || capacity<0)throw new ArgumentOutOfRangeException();
        var blocks=(ulong)(capacity/blockSize);
        if(AllocatedBlocks==0 || AllocatedBlocks>blocks || ReservedBlocks>blocks ||
           QuotaBlocks>blocks || QuotaBlocks!=0 && (AllocatedBlocks>QuotaBlocks || ReservedBlocks>QuotaBlocks))
            return new(null,null,null,false);
        long? Value(ulong n)=>n==0?null:checked((long)n*blockSize);
        return new(Value(AllocatedBlocks),Value(QuotaBlocks),Value(ReservedBlocks),true);
    }
}

public sealed partial class Container
{
    // Keep this optional cross-section small. Resolve only the space manager
    // from the selected descriptor ring, never from an unrelated checkpoint.
    const uint Spaceman=0x80000005;
    readonly record struct ManagerRef(ulong Id,long Block,int Size);
    ManagerRef Manager(Checkpoint point,CancellationToken cancel)
    {
        var nx=Descriptor(checked((int)(point.Block-descriptorBase)));
        ulong id=nx.U64(152);
        Need(id!=0,"检查点未提供空间管理对象。");
        long origin=nx.I64(120),total=nx.U32(108),head=nx.U32(144);
        int first=(int)nx.U32(136),pages=(int)nx.U32(140)-1;
        ManagerRef? found=null;
        long left=0,right=0;
        // A second pass proves that no other checkpoint mapping covers the
        // manager. Compare in logical ring order to account for wrapped peers.
        for(int pass=0;pass<2;pass++)
        {
            for(int j=0;j<pages;j++)
            {
                cancel.ThrowIfCancellationRequested();
                var cp=Descriptor((first+j)%descriptorCount);
                for(int k=0;k<cp.U32(36);k++)
                {
                    var entry=cp.Slice(40+40*k,40);
                    bool manager=entry.U64(24)==id && entry.U64(16)==0;
                    if(manager!=(pass==0))continue;
                    long block=entry.I64(32),size=entry.U32(8);
                    long start=(block-origin+total-head)%total,end=start+size/disk.Size;
                    if(!manager)
                    {
                        Need(end<=left || start>=right,"空间管理对象与其他检查点记录重叠。");
                        continue;
                    }
                    Need(!found.HasValue && entry.U32(0)==Spaceman && entry.U32(4)==0 && entry.U32(12)==0,
                        "空间管理对象的映射类型无效或不唯一。");
                    Need(size>0 && size<=256*1024 && size%disk.Size==0 && block>=origin &&
                        block<=origin+total-size/disk.Size && end<=nx.U32(148),"空间管理对象跨度过大或越界。");
                    found=new(id,block,(int)size);left=start;right=end;
                }
            }
            Need(found!=null,"未找到空间管理对象的映射。");
        }
        return found!.Value;
    }

    ContainerSpace ReadSpace(Checkpoint point,CancellationToken cancel)
    {
        try
        {
            var location=Manager(point,cancel);
            cancel.ThrowIfCancellationRequested();
            var bytes=GC.AllocateUninitializedArray<byte>(location.Size);
            disk.Source.Read(checked(location.Block*disk.Size),bytes);
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> sm=bytes;
            try
            {
                Blocks.Verify(sm,Spaceman,point.Xid,location.Id);
                Need(sm.U64(16)==point.Xid && sm.U32(28)==0,"空间管理对象的版本或子类型不匹配。");
            }
            catch(InvalidDataException ex)
            {
                return new(point.Xid,null,$"检查点 {point.Xid} 的空间管理对象校验失败（块 {location.Block}）。"+
                    ex.Message+"容器空闲空间未知，当前目录仅供受限读取。")
                {
                    ManagerInvalid=true,
                    Plan=new(0,0,"空间管理对象校验失败，无法核对分配表。")
                };
            }
            long blocks=disk.Count,perChunk=sm.U32(36),perCib=sm.U32(40),perCab=sm.U32(44);
            Need(sm.U32(32)==disk.Size && perChunk==8L*disk.Size && perCib==(disk.Size-40)/32 && perCab==(disk.Size-40)/8 &&
                 sm.I64(48)==blocks && sm.U64(96)==0 && disk.Capacity==checked(blocks*disk.Size),
                 "空间记录与所选容器布局不一致。");
            long chunks=(blocks-1)/perChunk+1,cibs=(chunks-1)/perCib+1;
            long free=sm.I64(72);
            Need(sm.I64(56)==chunks && sm.U32(64)==cibs && free>=0 && free<blocks &&
                (sm.U32(68)==0 || sm.U32(68)==(cibs-1)/perCab+1),"空间管理对象计数无效。");
            var counts=new ContainerSpace(point.Xid,checked(free*disk.Size),"所选检查点记录的容器共享空闲空间。只读盘不可写入。");
            try
            {
                var pool=SpacePool.Parse(sm,disk,location.Block);
                return counts with{Pool=pool,Plan=pool.Plan};
            }
            catch(Exception ex)when(ex is InvalidDataException or OverflowException)
            {
                return counts with{Plan=new(0,0,ex is OverflowException?"分配表超出支持范围。":ex.Message)};
            }
        }
        catch(Exception ex)when(ex is InvalidDataException or OverflowException)
        {
            return new(point.Xid,null,ex is OverflowException?"空间计数超出范围。":ex.Message);
        }
    }
}

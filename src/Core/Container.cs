using System.Buffers;
using System.Security.Cryptography;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

public sealed record Checkpoint(ulong Xid, long Block, long ObjectMap, IReadOnlyList<ulong> VolumeIds);
public sealed partial record VolumeHeader(ulong Id, ulong Xid, long Block, string Name, Guid Uuid,
    ulong FileCount, ulong DirectoryCount, ulong Snapshots, DateTime? ModifiedUtc,
    long ObjectMap, ulong RootId, ulong Incompatible, ulong Flags, string? Unsupported,
    long SnapshotTree=0,uint SnapshotTreeType=0,long ExtentTree=0,uint ExtentTreeType=0)
{
    public bool HashedNames => (Incompatible & 9) != 0;
    public bool CaseSensitive => (Incompatible & 1) == 0;

    internal static VolumeHeader Parse(ReadOnlySpan<byte> b,long block,VolumeHeader? origin=null)
    {
        Need(b.Slice(32,4).SequenceEqual("APSB"u8),"卷标识不符。");
        string name=CString(b.Slice(704,256));
        var id=origin?.Id??b.U64(8);
        var flags=b.U64(264);
        var incompat=b.U64(56);
        var uuid=new Guid(b[240..256],true);
        Need(uuid!=Guid.Empty,"卷 UUID 为空。");
        string? denied =
            (flags&1)==0 ? "此卷已加密。请使用原设备解锁，本程序不处理加密卷。" :
            (incompat&32)!=0 ? "暂不支持密封系统卷。" :
            (incompat&~0xbul)!=0 ? "卷使用了不支持的布局或正在恢复。" :
            b.U32(116)!=2 || (origin==null && b.I64(128)<=0) || b.U64(136)==0 ? "卷根目录类型或地址无效。" :
            b.U64(160)!=0 || b.U64(168)!=0 ? "卷正在回退，无法确认读取版本。" : null;
        return new(id,b.U64(16),block,string.IsNullOrWhiteSpace(name)?"未命名卷":name,
            uuid,b.U64(184),b.U64(192),b.U64(216),Date(b.I64(256)),origin?.ObjectMap??b.I64(128),b.U64(136),
            incompat,flags,denied,b.I64(152),b.U32(124),b.I64(144),b.U32(120))
        {
            ReservedBlocks=b.U64(72),QuotaBlocks=b.U64(80),AllocatedBlocks=b.U64(88),
            Role=b.U16(964),GroupId=new Guid(b.Slice(1008,16),true)
        };
    }
}

public sealed partial class Container
{
    readonly Blocks disk;
    readonly byte[] primary;
    readonly byte[] descriptors;
    readonly long descriptorBase;
    readonly int descriptorCount;
    readonly List<Checkpoint> checkpoints=[];
    internal bool Uses(ISource source)=>ReferenceEquals(disk.Source,source);
    public int BlockSize=>disk.Size;
    public long Capacity=>disk.Capacity;
    public Guid Uuid {get;}
    // Binds observations across partition switches without retaining the old container's
    // entire descriptor ring. The live stability check still rereads the source.
    internal string CheckpointIdentity
    {
        get
        {
            if(field!=null)return field;
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(primary);hash.AppendData(descriptors);
            return field=Convert.ToHexStringLower(hash.GetHashAndReset());
        }
    }
    public ScanLog Log {get;}=new();
    public IReadOnlyList<Checkpoint> Checkpoints=>checkpoints;
    public Checkpoint Latest=>checkpoints[0];

    public Container(ISource partition,CancellationToken cancel=default)
    {
        Span<byte> header=stackalloc byte[4096];
        partition.Read(0,header);
        ReadOnlySpan<byte> h=header;
        Need(h.Slice(32,4).SequenceEqual("NXSB"u8),"未发现 APFS 容器标识。");
        disk=new(partition,checked((int)h.U32(36)),h.I64(40));
        if (disk.Capacity<disk.Count*disk.Size)
            Log.Add("container.short","容器最后一块不完整。超出实际长度的文件不可读，未填补缺失字节。");
        primary=disk.Raw(0);
        ReadOnlySpan<byte> sb=primary;
        Need(sb[..4096].SequenceEqual(h),"容器头在读取时发生变化。");
        Blocks.Verify(sb,0x80000001,ulong.MaxValue,1);
        Uuid=new Guid(sb[72..88],true);
        Need(Uuid!=Guid.Empty,"容器标识为空。");
        Need(sb.U64(64)==2,"仅支持非融合的 APFS v2 容器。");
        descriptorBase=sb.I64(112);
        uint length=sb.U32(104);
        Need((length&0x80000000)==0,"暂不支持使用映射树的检查点描述区。");
        Need(length is >=2 and <= 65536 && length<=64*1024*1024/disk.Size && descriptorBase>0 &&
            descriptorBase <= disk.Count-length,"检查点描述区越界或过大。");
        descriptorCount=(int)length;
        disk.ProtectCheckpoints(sb);
        descriptors=new byte[descriptorCount*disk.Size];
        LoadDescriptors(descriptors,cancel);
        HashSet<ulong> seen=[];
        for(int n=0;n<descriptorCount;n++)
        {
            ReadOnlySpan<byte> page=Descriptor(n);
            if(!page.Slice(32,4).SequenceEqual("NXSB"u8)) continue;
            try
            {
                Blocks.Verify(page,0x80000001,ulong.MaxValue,1);
                Need(page[72..88].SequenceEqual(sb[72..88]) && page.U32(36)==disk.Size && page.I64(40)==disk.Count &&
                     page[104..128].SequenceEqual(sb[104..128]) && page.U64(64)==2,"检查点与容器布局不一致。");
                int first=checked((int)page.U32(136)),count=checked((int)page.U32(140));
                Need(first<descriptorCount && count>=2 && count<=descriptorCount &&
                    (first+count-1)%descriptorCount==n && page.U32(128)==(n+1)%descriptorCount,
                    "检查点描述区未形成完整序列。");
                long dataStart=page.I64(120),dataBlocks=page.U32(108);
                long dataIndex=page.U32(144),used=page.U32(148);
                Need(dataIndex<dataBlocks && used<=dataBlocks && page.U32(132)==(dataIndex+used)%dataBlocks,
                    "检查点数据区未形成完整序列。");
                ulong xid=page.U64(16);
                for(int j=0;j<count-1;j++)
                {
                    var index=(first+j)%descriptorCount;
                    var cp=Descriptor(index);
                    Blocks.Verify(cp,0x4000000c,xid,(ulong)(descriptorBase+index));
                    Need(cp.U64(16)==xid && (cp.U32(32)&1)==(j==count-2?1u:0u) &&
                        cp.U32(36)<=(disk.Size-40)/40,"检查点的映射序列无效。");
                    for(int k=0;k<cp.U32(36);k++)
                    {
                        var mapping=cp.Slice(40+40*k,40);
                        long paddr=mapping.I64(32);
                        uint size=mapping.U32(8);
                        Need(size>0 && size%disk.Size==0 && paddr>=dataStart && paddr<dataStart+dataBlocks &&
                            (paddr-dataStart+dataBlocks-dataIndex)%dataBlocks+size/disk.Size<=used,
                            "检查点映射超出本次数据区。");
                    }
                }
                long omap=page.I64(160);
                uint slots=page.U32(180);
                Need(omap>0 && omap<disk.Count && slots is >=1 and <= 100,"容器对象映射或卷槽无效。");
                List<ulong> ids=[];
                for(int i=0;i<100;i++)
                {
                    ulong id=page.U64(184+8*i);
                    if(id==0)continue;
                    Need(!ids.Contains(id),"卷标识重复。");
                    ids.Add(id);
                }
                Need(seen.Add(xid),"检查点版本重复。");
                checkpoints.Add(new(xid,descriptorBase+n,omap,ids));
            }
            catch(Exception e) when(e is InvalidDataException or OverflowException)
            {
                Log.Add("checkpoint.invalid",$"已忽略无效检查点（块 {descriptorBase+n}）。{e.Message}",false);
                if(page.U64(16)>highestInvalid) highestInvalid=page.U64(16);
            }
        }
        checkpoints.Sort((a,b)=>b.Xid.CompareTo(a.Xid));
        Need(checkpoints.Count>0,"没有校验通过的完整检查点。");
        if (Latest.Xid<sb.U64(16) || Latest.Xid<highestInvalid)
            Log.Add("checkpoint.old","检测到更新的检查点标记，当前只能使用较旧的检查点。");
    }
    readonly ulong highestInvalid;

    void LoadDescriptors(Span<byte> dst,CancellationToken cancel)
    {
        long off=checked(descriptorBase*disk.Size);
        while(!dst.IsEmpty)
        {
            cancel.ThrowIfCancellationRequested();
            int n=Math.Min(dst.Length,1024*1024);
            disk.Source.Read(off,dst[..n]);off+=n;dst=dst[n..];
        }
    }
    ReadOnlySpan<byte> Descriptor(int i)=>descriptors.AsSpan(i*disk.Size,disk.Size);

    public void VerifyStable(CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        if(disk.Source is IBufferedSource buffered)buffered.BeginPass(true,cancel);
        Need(disk.Raw(0).AsSpan().SequenceEqual(primary),"介质或卷的状态已改变，请重新打开。");
        int capacity=Math.Min(descriptors.Length,1024*1024);
        var area=ArrayPool<byte>.Shared.Rent(capacity);
        try
        {
            for(int at=0;at<descriptors.Length;at+=capacity)
            {
                cancel.ThrowIfCancellationRequested();
                int n=Math.Min(capacity,descriptors.Length-at);
                var part=area.AsSpan(0,n);
                disk.Source.Read(checked(descriptorBase*disk.Size+at),part);
                Need(part.SequenceEqual(descriptors.AsSpan(at,n)),"检测到新的写入或介质变化，已停止读取。");
            }
        }
        finally{ArrayPool<byte>.Shared.Return(area,true);}
    }

    public Selection Inspect(Checkpoint checkpoint,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        Need(checkpoints.Any(c=>ReferenceEquals(c,checkpoint)),"检查点不属于当前介质。");
        ScanLog log=Log.Clone();
        var view=disk.Fork();
        var map=new ObjectMap(view,checkpoint.ObjectMap,checkpoint.Xid,log,cancel,progress);
        List<VolumeHeader> volumes=[];
        foreach(ulong oid in checkpoint.VolumeIds)
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var loc=map.Lookup(oid);
                var data=view.Object(loc.Block,13,checkpoint.Xid,oid);
                ReadOnlySpan<byte> b=data;
                Need(loc.Xid==b.U64(16),"卷头的版本与映射不一致。");
                volumes.Add(VolumeHeader.Parse(b,loc.Block));
            }
            catch(Exception ex) when(ex is InvalidDataException or System.Text.DecoderFallbackException or OverflowException)
            {
                log.Add("volume.failed",$"不能读取卷 {oid}。{ex.Message}");
            }
        }
        var space=ReadSpace(checkpoint,cancel);
        // APFS Reference pp. 26–27, step 5: a malformed ephemeral object
        // compromises the checkpoint. For read-only recovery expose the
        // selected directory as partial instead of silently changing versions.
        if(space.ManagerInvalid)log.Add("space.manager.invalid",space.Detail);
        view.Pool=space.Pool;
        VerifyStable(cancel);
        return new Selection(this,view,checkpoint,volumes,log,space);
    }

    /// Only fallback at the container level. Never silently replace an incomplete file tree.
    public Selection OpenBest(CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        var skipped=new List<string>();
        foreach(var cp in Checkpoints.Take(32))
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                var selection=Inspect(cp,cancel,progress);
                if(selection.Volumes.Count==0 && cp.VolumeIds.Count!=0)
                {
                    skipped.Add($"版本 {cp.Xid} 的卷头均不可用。");
                    continue;
                }
                if(skipped.Count>0)
                    selection.Log.Add("checkpoint.fallback",skipped[0]+$" 正在查看历史检查点 {cp.Xid}。",true,skipped.Count);
                return selection;
            }
            catch(Exception e) when(e is InvalidDataException or OverflowException)
            {
                VerifyStable(cancel);
                skipped.Add($"版本 {cp.Xid} 无法读取。"+e.Message);
            }
        }
        throw new InvalidDataException($"没有可打开的卷索引。检查了 {skipped.Count} 个检查点。"+skipped.FirstOrDefault());
    }
}

public sealed partial class Selection
{
    readonly Container owner;
    readonly Blocks disk;
    public Checkpoint Checkpoint {get;}
    public ContainerSpace Space {get;}
    public ScanLog Log {get;}
    public IReadOnlyList<VolumeHeader> Volumes {get;}
    public bool Historical=>Checkpoint.Xid!=owner.Latest.Xid || owner.Log.Count("checkpoint.old")!=0;
    internal Selection(Container owner,Blocks disk,Checkpoint checkpoint,List<VolumeHeader> volumes,ScanLog log,ContainerSpace space)
    {
        this.owner=owner;this.disk=disk;Checkpoint=checkpoint;Log=log;Volumes=volumes;Space=space;
    }
    public Catalog Read(VolumeHeader volume,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        if(!Volumes.Any(h=>ReferenceEquals(volume,h)))throw new ArgumentException("卷与所选检查点不匹配。");
        if(volume.Unsupported is string reason)throw new NotSupportedException(reason);
        owner.VerifyStable(cancel);
        var log=Log.Clone();
        var view=disk.Fork();
        var map=new ObjectMap(view,volume.ObjectMap,volume.Xid,log,cancel,progress);
        var allocations=PhysicalIndex.Open(view,volume,log,cancel,progress);
        var result=FileTree.Read(view,map,volume,log,cancel,progress,Historical,owner.VerifyStable,allocations);
        result.Space=Space;
        result.Verify(true,cancel);
        return result;
    }
}

using static Apfs.Core.Bytes;
namespace Apfs.Core;

/// An APFS snapshot is a volume state explicitly retained by APFS. A checkpoint
/// from the descriptor ring alone gives no such guarantee about data blocks.
public sealed class Snapshot
{
    internal Selection Owner {get;}
    public VolumeHeader Origin {get;}
    internal long Superblock {get;}
    internal Blocks Index {get;}
    public ulong Xid {get;}
    public string Name {get;}
    public DateTime? CreatedUtc {get;}
    public uint Flags {get;}
    internal Snapshot(Selection owner,VolumeHeader origin,Blocks index,ulong xid,string name,long superblock,DateTime? created,uint flags)
    {
        Owner=owner;Origin=origin;Index=index;Xid=xid;Name=name;Superblock=superblock;CreatedUtc=created;Flags=flags;
    }
}

public sealed partial class Selection
{
    public IReadOnlyList<Snapshot> GetSnapshots(VolumeHeader volume,CancellationToken cancel=default)
    {
        if(!Volumes.Any(v=>ReferenceEquals(v,volume)))throw new ArgumentException("卷与所选检查点不匹配。");
        if(volume.Unsupported!=null)throw new NotSupportedException(volume.Unsupported);
        if(volume.Snapshots==0)return [];
        Need(volume.Snapshots<=100_000 && volume.SnapshotTreeType==0x40000002 && volume.SnapshotTree>0,
            "不支持此快照索引布局。");
        owner.VerifyStable(cancel);
        var view=disk.Fork();
        var snapshots=new Dictionary<ulong,Snapshot>();
        var names=new Dictionary<string,ulong>(StringComparer.Ordinal);
        var visited=new HashSet<long>();
        long keys=0;
        const ulong mask=(1UL<<60)-1;

        TreePage Visit(long addr,int? level,ulong upper)
        {
            cancel.ThrowIfCancellationRequested();
            Need(visited.Count<32_768 && visited.Add(addr),"快照索引过大或有循环。");
            bool root=level==null;
            var raw=view.Object(addr,root?0x40000002U:0x40000003U,upper);
            var node=new TreePage(raw,addr,root,false,level,16);
            for(int i=0;i<node.Count;i++)
            {
                var key=node.Key(i);
                var val=node.Value(i);
                if(!node.Leaf)
                {
                    Visit(val.I64(0),node.Level-1,node.Xid);
                    continue;
                }
                Need(++keys<=200_000,"快照记录过多。");
                ulong tag=key.U64(0);
                switch(tag>>60)
                {
                    case 1:
                    {
                        ulong xid=tag&mask;
                        Need(xid>0 && xid<=volume.Xid && key.Length==8 && val.Length>=52 &&
                            val.Length==50+val.U16(48) && val[^1]==0 && val.Length<=1075,
                            "快照元数据无效。");
                        string name=Utf8.GetString(val[50..^1]);
                        long block=val.I64(8);
                        Need(block>0 && block<view.Count && !name.Contains('\0') &&
                            snapshots.TryAdd(xid,new(this,volume,view,xid,name,block,Date(val.I64(16)),val.U32(44))),
                            "快照标识、名称或卷头位置无效。");
                        view.IndexBlocks.Add(block);
                        break;
                    }
                    case 11:
                    {
                        Need((tag&mask)==mask && key.Length is >=12 and <=1035 && key.Length==10+key.U16(8)
                            && key[^1]==0 && val.Length==8 && names.TryAdd(Utf8.GetString(key[10..^1]),val.U64(0)),
                            "快照名称索引无效。");
                        break;
                    }
                    default: throw new NotSupportedException("快照树中有未支持的记录。");
                }
            }
            return node;
        }
        var root=Visit(volume.SnapshotTree,null,volume.Xid);
        Need(root.TotalNodes==visited.Count && root.TotalKeys==keys && snapshots.Count==(int)volume.Snapshots &&
             names.Count==snapshots.Count && snapshots.Values.All(v=>names.TryGetValue(v.Name,out ulong item) && item==v.Xid),
             "快照的版本和名称未能一一对应。");
        owner.VerifyStable(cancel);
        return snapshots.Values.OrderByDescending(s=>s.Xid).ToArray();
    }

    public Catalog Read(Snapshot snap,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        if(!ReferenceEquals(this,snap.Owner))throw new ArgumentException("快照不属于此检查点。");
        if(snap.Flags!=0)throw new NotSupportedException("快照正在变更或带有不支持的标记。");
        owner.VerifyStable(cancel);
        var log=Log.Clone();
        var view=snap.Index.Fork();
        ReadOnlySpan<byte> header=view.Object(snap.Superblock,0x4000000d,snap.Xid);
        var saved=VolumeHeader.Parse(header,snap.Superblock,snap.Origin);
        Need(saved.Xid==snap.Xid && saved.Uuid==snap.Origin.Uuid && saved.CaseSensitive==snap.Origin.CaseSensitive,
            "快照卷头与当前卷不匹配。");
        if(saved.Unsupported!=null)throw new NotSupportedException(saved.Unsupported);
        var map=new ObjectMap(view,saved.ObjectMap,snap.Origin.Xid,log,cancel,progress,snap.Xid);
        var result=FileTree.Read(view,map,saved,log,cancel,progress,Historical,owner.VerifyStable,
            new PhysicalIndex("快照中的区段引用可能只有增量，未对独占归属作判断。"));
        result.Snapshot=snap;
        result.Space=Space;
        result.Verify(true,cancel);
        return result;
    }
}

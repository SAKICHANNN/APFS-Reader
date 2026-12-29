using System.Text;
using Apfs.Core;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Reader;

public enum VolumeRestriction { None, Encrypted, Sealed, Unsupported }

/// <summary>A choice for a current, read-only source. Capacity is shared by
/// volumes in one partition. Names are display data, never device selectors.</summary>
public sealed record ReadOnlyVolume(int Partition,Guid Container,ulong Checkpoint,long Capacity,
    Guid Volume,ulong Version,string Name,ulong Files,ulong Folders,VolumeRestriction Restriction)
{
    internal static ReadOnlyVolume From(int index,View view,VolumeHeader volume)=>
        new(index+1,view.Container.Uuid,view.Selection.Checkpoint.Xid,view.Container.Capacity,
            volume.Uuid,volume.Xid,volume.Name,volume.FileCount,volume.DirectoryCount,
            volume.Unsupported==null?VolumeRestriction.None:(volume.Flags&1)==0?VolumeRestriction.Encrypted:
            (volume.Incompatible&32)!=0?VolumeRestriction.Sealed:VolumeRestriction.Unsupported);

    internal bool Matches(DriveStatus state)=>state.ReadOnly && !state.ResourceStreams && !state.NeedsAttention &&
        state.Snapshot==null && state.NativeTargetName==null && state.DeviceWorkspace==null && state.WorkspaceName==null &&
        Partition==state.Partition && Container==state.ContainerId && Checkpoint==state.Checkpoint &&
        Capacity==state.Capacity && Volume==state.VolumeId && Version==state.VolumeXid && Name==state.VolumeName;

    public string? Problem=>Restriction switch
    {
        VolumeRestriction.None=>null,
        VolumeRestriction.Encrypted=>"此卷已加密，暂时无法在这里打开。",
        VolumeRestriction.Sealed=>"此系统卷受到保护，无法打开。",
        _=>"暂时无法打开这个卷。"
    };
}

public delegate Task<int?> ChooseReadOnlyVolume(IReadOnlyList<ReadOnlyVolume> volumes,CancellationToken cancel);

internal sealed class ChoiceCancelled:OperationCanceledException
{
    internal ChoiceCancelled():base("已取消选择。"){}
}

// One exchange on the original authenticated startup pipe. The source stays
// open in the same worker. Never accept a replacement path, UUID or version
// from the chooser, and never change the semantics of ordinary StartAsync.
internal sealed record VolumeOffer(Guid Ticket,ReadOnlyVolume[] Items)
{
    internal const int Limit=256;
    internal static void CheckRequest(DriveRequest request)
    {
        if(request is not {Demo:false,Images.Length:<=1,Partition:null,Volume:null,Checkpoint:null,
            Snapshot:null,AllowPartial:false,ResourceStreams:false,CheckSpace:false,Workspace:null,
            CreateWorkspace:false,PartitionIndex:null,ExpectedIndex:null,ExpectedWorkspace:null,
            NativeTarget:null,NativeBaseSha256:null,NativeDisk:null,Previous:null,HistoryBytes:null,
            ExpectedContainer:null,ExpectedVolumeXid:null} || (request.Device==null)!=(request.Images.Length==1))
            throw new ArgumentException("请选择一块硬盘或一个本机镜像，只读打开当前内容。");
    }

    internal static void CheckCurrent(View view)
    {
        var chosen=view.Selection;
        if(chosen.Checkpoint.Xid!=view.Container.Latest.Xid ||
            chosen.Volumes.Count==0 || chosen.Volumes.Count!=chosen.Checkpoint.VolumeIds.Count)
            throw new IOException("没能读全当前的卷列表。请用「浏览与核对」检查硬盘。");
    }

    internal static VolumeOffer Discover(DriveRequest request,Session session,CancellationToken cancel)
    {
        CheckRequest(request);
        if(session.Layout.Count is <1 or >64 || request.Device!=null && session.Layout.Count!=1)
            throw new IOException("无法直接列出这个磁盘的内容。请用「浏览与核对」查看。");
        var values=new List<ReadOnlyVolume>();
        for(int i=0;i<session.Layout.Count;i++)
        {
            cancel.ThrowIfCancellationRequested();
            var view=session.Preview(session.Layout[i],null,cancel);
            CheckCurrent(view);
            if(values.Count+view.Selection.Volumes.Count>Limit)
                throw new IOException("磁盘里的卷较多。请用「浏览与核对」选择要打开的卷。");
            foreach(var entry in view.Selection.Volumes)values.Add(ReadOnlyVolume.From(i,view,entry));
        }
        var offer=new VolumeOffer(Guid.NewGuid(),values.ToArray());
        offer.Check(request);
        return offer;
    }

    internal void Check(DriveRequest request)
    {
        CheckRequest(request);
        static InvalidDataException Invalid()=>new("卷列表不完整或无法区分。请重新打开磁盘。");
        if(Ticket==Guid.Empty || Items is not {Length:>0 and <=Limit})throw Invalid();
        var volumes=new HashSet<Guid>();
        var containers=new HashSet<Guid>();
        ReadOnlyVolume? previous=null;
        foreach(var row in Items)
        {
            if(row==null || row.Container==Guid.Empty || row.Volume==Guid.Empty || !volumes.Add(row.Volume) ||
                row.Capacity<4096 || row.Checkpoint==0 || row.Version==0 || row.Version>row.Checkpoint ||
                row.Partition is <1 or >64 || string.IsNullOrWhiteSpace(row.Name) ||
                Encoding.UTF8.GetByteCount(row.Name)>256 || !Enum.IsDefined(row.Restriction) ||
                request.Device is {} d && (row.Partition!=1 || row.Capacity>d.Size))throw Invalid();
            if(previous!=null && row.Partition==previous.Partition)
            {
                if(row.Container!=previous.Container || row.Checkpoint!=previous.Checkpoint || row.Capacity!=previous.Capacity)
                    throw Invalid();
            }
            else if(row.Partition!=(previous?.Partition??0)+1 || !containers.Add(row.Container))throw Invalid();
            previous=row;
        }
    }

    internal ReadOnlyVolume Get(int index)
    {
        if((uint)index>=(uint)Items.Length)throw new InvalidDataException("选择已过期。请重新打开磁盘。");
        var item=Items[index];
        if(item.Problem is string problem)throw new NotSupportedException(problem);
        return item;
    }

    internal async Task<int> ChooseAsync(DriveRequest request,ChooseReadOnlyVolume choose,CancellationToken cancel)
    {
        Check(request);
        cancel.ThrowIfCancellationRequested();
        int index=await choose(Array.AsReadOnly(Items),cancel).ConfigureAwait(false)??throw new ChoiceCancelled();
        cancel.ThrowIfCancellationRequested();
        _=Get(index);
        return index;
    }

    internal int Reply(Message answer)
    {
        if(answer is not {Kind:"selected",Request:null,Status:null,Text:null,Key:null,Offer:null,Selected:int index} ||
            answer.Id!=Ticket)
            throw new InvalidDataException("没有收到本次的卷选择。");
        _=Get(index);
        return index;
    }

    internal DriveRequest Bind(DriveRequest request,int index)
    {
        Check(request);
        var item=Get(index);
        // No historical checkpoint request. Inspect the current version
        // again, and compare it to the choice before reading any directory.
        return request with{Partition=request.Device==null?item.Partition:null,
            Volume=item.Volume,ExpectedVolumeXid=item.Version,ExpectedContainer=item.Container};
    }
}

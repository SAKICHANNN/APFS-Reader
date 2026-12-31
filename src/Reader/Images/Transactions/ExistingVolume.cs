using Apfs.Core;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

// Read-only inventory for copy-on-write planning. Inspect a detached
// image, generated page view or pinned regular file, never a writable handle.
// Passing these checks does not authorize allocating a single block.
internal sealed partial class ExistingVolume
{
    const int B=4096;
    const ulong Mask=(1UL<<60)-1;
    readonly Pages image;
    readonly SortedSet<int> objects=[];
    readonly Dictionary<ulong,int> nodes=[];
    readonly int containerPages;
    readonly bool containerSequential,volumeSequential;
    internal readonly Guid ContainerId;
    internal readonly VolumeHeader Volume;
    internal readonly Checkpoint Checkpoint;
    internal readonly ImageTree Catalog,References;
    internal readonly Apfs.Core.Catalog View;
    internal readonly CatalogNames Names;

    // A fresh volume can have neither a last unmount nor a last edit.
    // Include its formatter and most recent modifier, even after a clock rollback.
    ulong TimeFloor()
    {
        var header=Page((int)Volume.Block);
        return Math.Max(Math.Max(header.U64(64),header.U64(256)),Math.Max(header.U64(304),header.U64(352)));
    }

    internal int BlockCount=>checked((int)(image.Length/B));
    internal long Length=>image.Length;
    internal void CopyTo(long offset,Span<byte> buffer)=>image.Read(offset,buffer);
    internal int CatalogPages=>nodes.Count;
    internal int[] Metadata=>[..objects];
    internal int ContainerPages=>containerPages;
    internal int DataPages {get;}

    sealed class Memory(byte[] bytes):ISource
    {
        internal ReadOnlySpan<byte> Page(int block)=>bytes.AsSpan(checked(block*B),B);
        public long Length=>bytes.Length;
        public void Read(long at,Span<byte> target)
        {
            Bounds.Require(Length,at,target.Length);
            bytes.AsSpan((int)at,target.Length).CopyTo(target);
        }
        public void Dispose(){}
    }

    static void Need(bool ok,string why)
    {
        if(!ok)throw new InvalidDataException("APFS existing image: "+why);
    }

    int Address(ulong block)
    {
        Need(block>0 && block<(ulong)BlockCount,"page address");
        return (int)block;
    }
    ReadOnlySpan<byte> Page(int block)=>image.Page(block);

    static Pages Detach(ReadOnlySpan<byte> data,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Need(data.Length is >=(4<<20) and <=(128<<20) && data.Length%B==0,"single-chunk capacity");
        return new(new Memory(data.ToArray()));
    }

    internal ExistingVolume(ReadOnlySpan<byte> data,CancellationToken cancel=default)
        :this(Detach(data,cancel),false,cancel){}

    // The caller must keep the immutable generated base alive for all revisions.
    internal static ExistingVolume InspectGenerated(ChunkPageView source,CancellationToken cancel=default)
        =>new(new Pages(source),false,cancel);

    internal static bool FlatSize(long bytes)=>bytes is >=(4L<<20) and <=(512L<<20) && bytes%B==0;

    // Live editing additionally requires a tested multi-checkpoint layout.
    internal static bool EditSize(long bytes)=>FlatSize(bytes) || bytes is (1L<<30) or (4L<<30) or (16L<<30);

    // A single open regular file, held read-only by the caller until
    // publication. Never adopt a path or a device supplied as an ISource.
    internal static ExistingVolume BorrowFlat(ImageSource input,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(!EditSize(input.Length))
            throw new NotSupportedException("This drive mode requires a flat APFS image of 4 to 512 MiB or exactly 1, 4 or 16 GiB.");
        return BorrowRevision(input,cancel);
    }

    internal static bool RevisionSize(long bytes)=>bytes is >=(4L<<20) and <=(16L<<30) && bytes%B==0;

    internal static ExistingVolume BorrowRevision(ImageSource input,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(!RevisionSize(input.Length))
            throw new NotSupportedException("This save mode requires a 4 MiB to 16 GiB flat APFS image.");
        Need(input.SameFile,"original image changed before inspection");
        var result=new ExistingVolume(new Pages(input),false,cancel);
        Need(input.SameFile,"original image changed during inspection");
        return result;
    }

    ExistingVolume(Pages bytes,bool previous,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Need(bytes.Length is >=(4L<<20) and <=(64L<<30) && bytes.Length%B==0,"image capacity");
        image=bytes;
        var box=new Container(image,cancel);
        ContainerId=box.Uuid;
        Need(!previous || box.Checkpoints.Count>1,"prior checkpoint missing");
        Checkpoint=box.Checkpoints[previous?1:0];
        ulong xid=Checkpoint.Xid;
        Need(box.BlockSize==B && box.Capacity==image.Length && box.Log.IsEmpty &&
            Checkpoint.VolumeIds.Count==1 && xid is >0 and <ulong.MaxValue,"container layout or history");
        var primary=Page(0);
        var nx=Page(Address((ulong)Checkpoint.Block));
        Need(previous || primary[8..984].SequenceEqual(nx[8..984]) && primary[992..].SequenceEqual(nx[992..]) &&
            primary.U64(984)>=nx.U64(984),"clean primary and latest descriptor");
        Need(nx.U64(96)==xid+1 && nx.U64(40)==(ulong)BlockCount,"transaction and capacity");
        var selection=box.Inspect(Checkpoint,cancel);
        Need(selection.Volumes.Count==1 && selection.Log.IsEmpty && selection.Historical==previous,"selected volume");
        Volume=selection.Volumes[0];
        Need(Volume.Xid==xid && Volume.Unsupported==null && Volume.Role==0 && Volume.Flags==1 &&
            Volume.Incompatible is 1 or 8 && Volume.GroupId==Guid.Empty && Volume.Snapshots==0 &&
            Volume.QuotaBlocks==0 && Volume.ReservedBlocks==0 && Volume.ExtentTreeType==0x40000002 &&
            Volume.SnapshotTreeType==0x40000002,"unsupported volume features");
        Names=Volume.CaseSensitive?CatalogNames.Unicode9:CatalogNames.Unicode9Folded;
        Need(selection.Space.Pool!=null && selection.Space.Plan.Supported,"allocation pool unavailable");
        var tree=View=selection.Read(Volume,cancel);
        var space=selection.CheckSpace(tree,cancel);
        Need(!tree.Partial && !tree.Faulted && tree.VolumeSpace.Consistent &&
            tree.Allocations is {Complete:true,Conflicts:0,Shared:0,Unchecked:0} &&
            space is {Complete:true,Consistent:true,AddressTables:0,Maps:>0} &&
            space.Chunks==Chunks && space.Groups==Groups && space.Maps<=Chunks,
            "incomplete catalog or allocation review");

        // Independently resolve both maps. The container owns the volume
        // header, while its object map and filesystem trees are volume-owned.
        var container=ReadMap(Checkpoint.ObjectMap,xid,true,cancel,out containerSequential);
        Need(container.Count==1 && container.TryGetValue(Volume.Id,out var mapped) &&
            mapped==Volume.Block,"volume object map");
        containerPages=objects.Count;
        var records=ReadMap(Volume.ObjectMap,xid,false,cancel,out volumeSequential);
        foreach(var pair in records)nodes.Add(pair.Key,pair.Value);
        Need(nodes.Count==tree.Stats.TreePages && nodes.Count==tree.Stats.Mappings,"catalog mapping count");
        var pages=nodes.ToDictionary(p=>p.Key,p=>Page(p.Value).ToArray());
        Catalog=ImageTree.Decode(ImageTreeKind.Catalog,Volume.RootId,xid,pages,names:Names,allowPlainInsert:true);
        References=Physical(ImageTreeKind.ExtentRef,(ulong)Volume.ExtentTree,xid,cancel);
        var snapshot=Page(Claim((ulong)Volume.SnapshotTree));
        Blocks.Verify(snapshot,0x40000002,xid,(ulong)Volume.SnapshotTree);
        Need(snapshot.U32(28)==16 && (snapshot.U16(32)&0x7FFF)==3 && snapshot.U16(34)==0 &&
            snapshot.U32(36)==0 && snapshot.U64(B-16)==0 && snapshot.U64(B-8)==1,"snapshot tree");

        var used=new bool[BlockCount];
        foreach(int block in objects)used[block]=true;
        var extents=References.Records;
        Need(extents.Length==tree.Allocations.Records,"extent count");
        foreach(var extent in extents)
        {
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> key=extent.Key,value=extent.Value;
            int first=Address(key.U64(0)&Mask);
            ulong packed=value.U64(0),size=packed&Mask;
            Need(packed>>60==1 && size>0 && size<=(ulong)(BlockCount-first) && value.U32(16)==1 &&
                !used.AsSpan(first,(int)size).Contains(true),"invalid or shared physical extent");
            used.AsSpan(first,(int)size).Fill(true);
            DataPages+=(int)size;
        }
        Need((ulong)(DataPages+objects.Count-containerPages)==Volume.AllocatedBlocks,"volume ownership total");
        ownership=ReadOwnership(extents,cancel);
        allocation=InspectAllocation(selection.Space.Pool!,space,cancel);
        if(!previous)
        {
            retired=box.Checkpoints.Skip(2).Select(p=>Address((ulong)p.Block)).ToArray();
            if(box.Checkpoints.Count>1)
            {
                prior=new ExistingVolume(image,true,cancel);
                CheckTransition(prior,cancel);
            }
            else Need(xid==1,"missing predecessor");
        }
        tree.Verify(true,cancel);
        cancel.ThrowIfCancellationRequested();
    }

    int Claim(ulong block)
    {
        int at=Address(block);
        Need(objects.Add(at),"duplicate metadata page");
        return at;
    }

    // Keep the metadata work budget independent of the container size.
    ImageTree Physical(ImageTreeKind kind,ulong root,ulong upper,CancellationToken cancel)
        =>ImageTree.Physical(kind,root,upper,oid=>
        {
            cancel.ThrowIfCancellationRequested();
            return Page(Claim(oid)).ToArray();
        },Math.Min(32768,BlockCount-objects.Count),allowPlainInsert:true);

    Dictionary<ulong,int> ReadMap(long address,ulong upper,bool container,CancellationToken cancel,out bool sequential)
    {
        ReadOnlySpan<byte> map=Page(Claim((ulong)address));
        Blocks.Verify(map,0x4000000B,upper,(ulong)address);
        Need(map.U32(28)==0 && map.U32(32)==(container?1u:0u) && map.U32(36)==0 &&
            map.U32(40)==0x40000002 && !map[56..88].ContainsAnyExcept((byte)0),"object map features");
        ulong xid=map.U64(16);
        var tree=Physical(ImageTreeKind.ObjectMap,map.U64(48),xid,cancel);
        sequential=tree.SequentialInsert;
        var result=new Dictionary<ulong,int>();
        foreach(var row in tree.Records)
        {
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> key=row.Key,value=row.Value;
            ulong id=key.U64(0),version=key.U64(8);
            int block=Claim(value.U64(8));
            var page=Page(block);
            Need(value.U32(0)==0 && value.U32(4)==B && version>0 && version<=xid &&
                page.U64(8)==id && page.U64(16)==version && result.TryAdd(id,block),
                "ambiguous object version, flags or size");
        }
        return result;
    }
}

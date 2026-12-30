using Apfs.Core;
using System.Numerics;
using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

internal enum ChunkReadMode { Full,Sample }

// Counts are totals over every visible checkpoint. ComparedBytes counts
// file bytes only, never padding or metadata. Sample remains Sample even
// if all files happen to be small enough for exhaustive comparison.
internal sealed record ChunkVerification(long LatestXid,int Checkpoints,int Files,int Directories,
    long TotalBytes,long ComparedBytes,ChunkReadMode Mode);

internal static class ChunkVerify
{
    const int B=ChunkLayout.BlockSize;
    const int Buffer=65536;

    // Catalogs are oldest first, omitting XID 1. Callers must pin the
    // source and the independent expected providers for the entire pass.
    // No readback from these providers establishes their original identity.
    internal static ChunkVerification Verify(ChunkLayout g,ISource source,Guid container,Guid volume,
        string label,ulong created,IReadOnlyList<ChunkCatalog> catalogs,ChunkReadMode mode,
        CancellationToken cancel=default,Action<long,byte[]>? record=null)
    {
        ArgumentNullException.ThrowIfNull(g);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(catalogs);
        cancel.ThrowIfCancellationRequested();
        Need(Enum.IsDefined(mode) && source.Length==g.Length && container!=Guid.Empty && volume!=Guid.Empty &&
            container!=volume && !string.IsNullOrEmpty(label) && created>0,"mode, length or identity");
        int n=catalogs.Count;
        Need(n is >=0 and <=3,"catalog count");
        var expected=new ChunkCatalog[n];
        for(int i=0;i<n;i++)expected[i]=catalogs[i]??throw new InvalidDataException("Missing catalog.");
        long last=n==0?1:expected[^1].Xid;
        Need(last>=1 && Math.Min(3,last-1)==n,"incomplete history");
        for(int i=0;i<n;i++)
            Need(expected[i].Xid==last-(n-1-i) && expected[i].Created==created &&
                (i==0 || expected[i-1].NextObjectId<=expected[i].NextObjectId &&
                expected[i-1].Modified<=expected[i].Modified),"catalog order or identity");

        int count=(int)Math.Min(3,last);
        var box=new Container(source,cancel);
        Need(box.Log.IsEmpty && box.Uuid==container && box.BlockSize==B && box.Capacity==g.Length &&
            box.Latest.Xid==(ulong)last && box.Checkpoints.Count==count,"wrong container or selectable history");
        Clean(g,source,last);
        long total=0,compared=0;
        int files=0,folders=0;
        byte[] actual=new byte[Buffer],reference=new byte[Buffer];
        int earlier=0;
        ulong? allocatedTotal=null;
        try
        {
            for(int age=count-1;age>=0;age--)
            {
                cancel.ThrowIfCancellationRequested();
                long xid=last-age;
                var cp=box.Checkpoints[age];
                var plan=xid==1?null:expected[n-age-1];
                Need(cp.Xid==(ulong)xid && cp.Block==g.Nx(xid) &&
                    cp.VolumeIds is [1026UL],"unexpected checkpoint or volume list");
                var view=box.Inspect(cp,cancel);
                Need(view.Volumes.Count==1 && view.Historical==(age!=0),"unexpected selected view");
                var tree=view.Read(view.Volumes.Single(),cancel);
                var space=view.CheckSpace(tree,cancel);
                int used=Metadata(g,source,tree,space,cp,volume,label,created,plan,earlier,age==0,ref allocatedTotal);
                earlier+=used;
                ulong changed=plan?.RootChanged??created;
                Need(FreshWorkspace.Describe(tree.Root)==new FreshItem(2,1,"",true,0,created,changed,
                    changed,created),"root identity or times");

                var seen=new Dictionary<ulong,Entry>();
                foreach(var entry in tree.Root.Descendants())
                {
                    cancel.ThrowIfCancellationRequested();
                    Need(seen.TryAdd(entry.ObjectId,entry),"duplicate visible inode");
                }
                Need(seen.Count==(plan?.Items.Count??0),"visible item count");
                if(plan!=null)
                {
                    using var fingerprint=mode==ChunkReadMode.Full && record!=null?new ChunkPayload(plan):null;
                    int cursor=g.VolumeStart(xid),index=0;
                    foreach(var item in plan.Items)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if(!seen.Remove(item.Id,out var e))throw new InvalidDataException("Missing expected inode.");
                        // Exact original component plus parent and stable ID
                        // at every node uniquely determines each full path.
                        Need(FreshWorkspace.Describe(e)==item && e.OriginalName==item.Name &&
                            e.Parent?.ObjectId==item.Parent,"path, type, length, inode or timestamps");
                        if(item.Folder){folders++;continue;}
                        files++;
                        total=checked(total+item.Length);
                        if(item.Length==0)
                        {
                            Need(e.Data is Inline && e.Allocation==AllocationCheck.NoExternalData &&
                                !plan.Catalog.DataStarts.ContainsKey(item.Id),
                                "unexpected empty stream allocation");
                            continue;
                        }
                        if(e.Data is not ExtentData data)throw new InvalidDataException("Not an ordinary stream.");
                        Need(index<plan.Extents.Count,"missing expected body");
                        var body=plan.Extents[index++];
                        int pages=checked((int)((item.Length+B-1)/B));
                        long offset=(long)cursor*B,allocated=(long)pages*B;
                        Need(body.Block==cursor && body.Length==item.Length &&
                            plan.Catalog.DataStarts.TryGetValue(item.Id,out ulong block) && block==(ulong)cursor &&
                            data.Parts is [var run] && run.Logical==0 && run.Physical==offset && run.Count==allocated &&
                            data.Allocated==allocated && e.Allocation==AllocationCheck.Matched,"physical file mapping");
                        compared+=Compare(tree,e,body,mode,actual,reference,fingerprint,cancel);
                        if(allocated!=item.Length)
                        {
                            var tail=actual.AsSpan(0,(int)(allocated-item.Length));
                            source.Read(offset+item.Length,tail);
                            Need(!tail.ContainsAnyExcept((byte)0),"nonzero stream padding");
                        }
                        cursor+=pages;
                    }
                    Need(index==plan.Extents.Count && plan.Catalog.DataStarts.Count==index &&
                        (ulong)(cursor-g.VolumeStart(xid))==plan.Catalog.DataBlocks,"extent coverage");
                    if(fingerprint!=null)record!(xid,fingerprint.Finish());
                }
                Need(seen.Count==0,"unexpected entry");
                tree.Verify(true,cancel);
            }
            cancel.ThrowIfCancellationRequested();
            Need(source.Length==g.Length && (mode!=ChunkReadMode.Full || total==compared),"incomplete readback");
            box.VerifyStable(cancel);
            cancel.ThrowIfCancellationRequested();
            return new(last,count,files,folders,total,compared,mode);
        }
        finally{Array.Clear(actual);Array.Clear(reference);}
    }

    // Every byte must differ from its expected value before a read. This
    // includes the final short tail and readers that claim a full transfer.
    internal static void PrepareReadback(ReadOnlySpan<byte> expected,Span<byte> output)
    {
        if(output.Length!=expected.Length || expected.Overlaps(output))
            throw new ArgumentException("Readback buffers must be separate and equal in length.");
        int i=0;
        if(Vector.IsHardwareAccelerated)
        {
            int width=Vector<byte>.Count;
            for(;i<=expected.Length-width;i+=width)
                (~new Vector<byte>(expected.Slice(i,width))).CopyTo(output.Slice(i,width));
        }
        for(;i<expected.Length;i++)output[i]=(byte)~expected[i];
    }

    static long Compare(Catalog tree,Entry file,ChunkPageExtent body,ChunkReadMode mode,
        byte[] actual,byte[] reference,ChunkPayload? fingerprint,CancellationToken cancel)
    {
        void Check(long offset,int length)
        {
            cancel.ThrowIfCancellationRequested();
            var a=actual.AsSpan(0,length);
            var b=reference.AsSpan(0,length);
            tree.Read(file,offset,a);
            cancel.ThrowIfCancellationRequested();
            // A provider that reports success without filling the span
            // must not accidentally match a previous window or zeroes.
            PrepareReadback(a,b);
            Need(body.Read(offset,b)==length,"short expected body");
            cancel.ThrowIfCancellationRequested();
            if(!a.SequenceEqual(b))
                throw new InvalidDataException($"APFS body mismatch at XID {tree.Volume.Xid}, inode {file.ObjectId}, window {offset}.");
            fingerprint?.Append(a,offset+length==file.Length);
        }
        if(mode==ChunkReadMode.Sample && file.Length>3*B)
        {
            Check(0,B);Check((file.Length-B)/2,B);Check(file.Length-B,B);
            return 3*B;
        }
        for(long at=0;at<file.Length;at+=Buffer)Check(at,(int)Math.Min(Buffer,file.Length-at));
        return file.Length;
    }

    static int Metadata(ChunkLayout g,ISource source,Catalog tree,SpaceReview space,Checkpoint cp,
        Guid volume,string label,ulong created,ChunkCatalog? plan,int earlier,bool latest,ref ulong? allocatedTotal)
    {
        var v=tree.Volume;
        var s=tree.Stats;
        var items=plan?.Items??[];
        int files=items.Count(i=>!i.Folder),directories=items.Count-files;
        long bytes=items.Sum(i=>i.Length);
        long xid=(long)cp.Xid;
        Need(tree.Log.IsEmpty && !tree.Partial && !tree.Faulted && tree.Historical!=latest && tree.Snapshot==null &&
            v.Id==1026 && v.Xid==cp.Xid && v.Uuid==volume && v.Name==label && v.RootId==1027 &&
            v.Flags==1 && v.Incompatible==8 && v.Role==0 && v.GroupId==Guid.Empty &&
            v.Snapshots==0 && v.SnapshotTree==g.Snapshot && v.QuotaBlocks==0 && v.ReservedBlocks==0 &&
            v.FileCount==(ulong)files && v.DirectoryCount==(ulong)directories,"volume or declared counts");
        Need(s is {PathsToReview:0,DifferentLinkCounts:0,FoldersWithGaps:0,UnreachableFiles:0,Unavailable:0} &&
            s.RegularInodes==files && s.VisibleFiles==files && s.ReadableFiles==files && s.Folders==directories &&
            s.VisibleBytes==bytes && s.Mappings==s.TreePages,"incomplete catalog or wrong statistics");
        Need(tree.Allocations is {Complete:true,Shared:0,Conflicts:0,Unchecked:0} &&
            tree.Allocations.Records==(plan?.Extents.Count??0) && tree.VolumeSpace.Consistent &&
            space is {Complete:true,Consistent:true,AddressTables:0} && space.Checkpoint==cp.Xid &&
            space.Groups==g.Cibs && space.Chunks==g.Chunks && space.Maps>0 && space.Maps<=g.Chunks,
            "extent ownership or space review");

        int start=xid==1?g.Catalog:g.VolumeStart(xid);
        long root=start+(long)(plan?.Catalog.DataBlocks??0);
        long mapRoot=root+s.TreePages+tree.Allocations.Pages+(xid==1?1:0);
        long end=v.Block+3;
        Need((xid==1?end==g.First:end<=start+g.VolumeWidth) && end>=start+7 &&
            v.ExtentTree==root+s.TreePages && v.ObjectMap==mapRoot+s.IndexPages &&
            v.ObjectMap+1==v.Block && cp.ObjectMap==end-1,"metadata ranges");
        int used=xid==1?7:checked((int)(end-start));
        Need(v.AllocatedBlocks==(ulong)(used-2),"volume allocation including shared snapshot");
        var page=new byte[B];
        source.Read(root*B,page);
        Need(Bytes.Valid(page) && Long(page,8)==1027 && Long(page,16)==cp.Xid &&
            Long(page,4088)==(ulong)s.TreePages,"physical catalog root");
        source.Read(v.Block*B,page);
        ulong modified=plan?.Modified??created;
        Need(Bytes.Valid(page) && Long(page,40)==2 && Long(page,176)==(plan?.NextObjectId??16) && Long(page,304)==created &&
            Long(page,312)==1 && Long(page,256)==modified && Long(page,64)==(xid==1?created:modified+2) &&
            (xid==1 || Long(page,352)==modified+1 && Long(page,360)==cp.Xid) &&
            Long(page,224)>=Long(page,232) && Long(page,224)-Long(page,232)==v.AllocatedBlocks,
            "volume timestamps, high water or cumulative counts");

        ulong allocated=Long(page,224);
        if(xid==1)Need(allocated==5,"initial allocation counter");
        if(allocatedTotal is ulong prior)
            Need(allocated>=prior && allocated-prior==v.AllocatedBlocks-1,"allocation counter discontinuity");
        allocatedTotal=allocated;

        // Earlier history outside the visible window is not a trusted input
        // here. For the newest view every deferred range is directly known.
        source.Read(g.Offset(g.Data(xid)+1),page);
        ulong deferred=Long(page,240);
        Need(Bytes.Valid(page) && Long(page,8)==1024 && Long(page,16)==cp.Xid &&
            deferred<=(ulong)(g.Blocks-g.Catalog-1-used) && deferred>=(ulong)earlier &&
            (!latest || deferred==(ulong)earlier) && (xid!=2 || deferred==7),"main deferred count");
        int free=g.Blocks-g.Catalog-1-used-(int)deferred;
        Need(free>=g.Blocks-g.Limit && Long(page,72)==(ulong)free &&
            space.CountedFreeBytes==(long)free*B,"free block accounting");
        return used;
    }

    static void Clean(ChunkLayout g,ISource source,long xid)
    {
        var primary=new byte[B];
        var nx=new byte[B];
        source.Read(0,primary);
        source.Read(g.Offset(g.Nx(xid)),nx);
        Need(Bytes.Valid(primary) && Bytes.Valid(nx) && Long(primary,16)==(ulong)xid &&
            primary.AsSpan(8,976).SequenceEqual(nx.AsSpan(8,976)) &&
            primary.AsSpan(992).SequenceEqual(nx.AsSpan(992)) &&
            (xid==1?Long(primary,984)==0 && Long(nx,984)==0:
                Long(nx,984)<ulong.MaxValue && Long(primary,984)==Long(nx,984)+1),"incomplete block zero");
    }

    static ulong Long(byte[] p,int at)=>ReadUInt64LittleEndian(p.AsSpan(at));
    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("APFS readback: "+reason);
    }
}

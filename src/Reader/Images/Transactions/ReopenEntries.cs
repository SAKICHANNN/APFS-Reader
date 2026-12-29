using Apfs.Mount;
using Apfs.Core;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

// Extraction from a pinned, independently authenticated native
// output. A Catalog cannot prove the original raw records or cover invisible
// metadata. The caller proves whole-image provenance and stability, and
// keeps this exact selection and source alive until import has finished.
internal static class ReopenEntries
{
    static void Need(bool ok,string why)
    {
        if(!ok)throw new InvalidDataException("APFS workspace source: "+why);
    }

    static void Check(Selection selection,Catalog catalog)
    {
        var v=catalog.Volume;
        var cp=selection.Checkpoint;
        Need(!selection.Historical && selection.Log.IsEmpty && catalog.Log.IsEmpty &&
            cp.Xid>1 && cp.VolumeIds is [1026] && selection.Volumes is [var only] &&
            ReferenceEquals(only,v) && ReferenceEquals(selection.Space,catalog.Space) &&
            selection.Space.Checkpoint==cp.Xid && catalog.BlockSize==4096,
            "expected one current native volume and its own catalog");
        WorkspaceProjection.Healthy(catalog,cp.Xid);
        Need(v is {Id:1026,RootId:1027,Flags:1,Incompatible:8,Role:0,Unsupported:null,
                QuotaBlocks:0,ReservedBlocks:0,SnapshotTree:>0,SnapshotTreeType:0x40000002,
                ExtentTree:>0,ExtentTreeType:0x40000002} && v.GroupId==Guid.Empty &&
            catalog.Allocations.Shared==0 && catalog.DetachedSummary is {Considered:0,BudgetExceeded:false} &&
            catalog.Stats is {AdditionalNames:0,MultiNameFiles:0,Unavailable:0,LocatedBranches:0} &&
            catalog.Stats.Mappings==catalog.Stats.TreePages,"unsupported volume, links or incomplete coverage");
    }

    static FreshItem Describe(Entry entry,long fileLimit)
    {
        var row=FreshWorkspace.Describe(entry);
        static bool Exact(ulong nanos)=>nanos is >0 and <=long.MaxValue && nanos%100==0;
        Need(Exact(row.Created) && Exact(row.Modified) && Exact(row.Changed) && Exact(row.Accessed),
            "time cannot be represented exactly");
        Need(entry is {NameSet:null,ReportedChildren:null} && entry.OriginalName==row.Name &&
            entry.Kind is EntryKind.Folder or EntryKind.File && !entry.LinkCountDiffers,
            "aliased, linked or unsupported entry");
        if(row.Folder)
            Need(row.Length==0 && entry.Data==null,"directory with data");
        else
        {
            Need(entry.Children.Count==0 && row.Length>=0 && row.Length<=fileLimit,
                "invalid file or input profile limit exceeded");
            if(row.Length==0)
                Need(entry.Data is Inline && entry.Allocation==AllocationCheck.NoExternalData,"allocated empty stream");
            else
            {
                long allocated=(row.Length+4095)&~4095L;
                Need(entry.Data is ExtentData data && entry.Allocation==AllocationCheck.Matched &&
                    data.Parts is [var run] && run.Logical==0 && run.Physical>0 &&
                    run.Count==allocated && data.Allocated==allocated,"noncanonical or shared file extent");
            }
        }
        return row;
    }

    // Native writable image admission has a separate, narrower profile.
    // Larger local workspaces must not silently widen native image imports.
    internal static ChunkItem[] Extract(Selection selection,Catalog catalog,CancellationToken cancel=default)=>
        ExtractBounded(selection,catalog,(long)WorkspaceData.Page*WorkspaceData.LegacyBlocks,cancel);

    // Offline replay has no writable workspace page table. Its largest
    // contiguous file is bounded by one slot minus the catalog reserve
    // and one entry. InspectLayout separately checks the sum of all rows.
    internal static ChunkItem[] ExtractHistory(Selection selection,Catalog catalog,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Need(ChunkVolume.SupportsHistory(catalog.Capacity),"unsupported history geometry");
        var layout=ChunkLayout.For(checked((int)(catalog.Capacity>>20)));
        long limit=(long)(layout.VolumeWidth-17)*ChunkLayout.BlockSize;
        return ExtractBounded(selection,catalog,limit,cancel);
    }

    static ChunkItem[] ExtractBounded(Selection selection,Catalog catalog,long fileLimit,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        catalog.Verify(true,cancel);
        Check(selection,catalog);
        var review=catalog.SpaceReview!;
        var root=Describe(catalog.Root,fileLimit);
        Need(root is {Id:2,Parent:1,Name:"",Folder:true} && catalog.Root.Parent==null &&
            root.Created==root.Accessed && root.Modified==root.Changed,"unexpected root metadata");
        var rows=new SortedDictionary<ulong,ChunkItem>();
        var queue=new Queue<(Entry Folder,int Depth)>();
        queue.Enqueue((catalog.Root,0));
        int files=0,streams=0;
        long bytes=0;
        while(queue.TryDequeue(out var directory))
        {
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var entry in directory.Folder.Children)
            {
                cancel.ThrowIfCancellationRequested();
                Need(rows.Count<1536 && directory.Depth<32 && entry.Parent==directory.Folder &&
                    entry.ObjectId is >=16 and <((1UL<<60)-1) && entry.OriginalName.Length<=120 &&
                    names.Add(entry.OriginalName),"unexpected depth, parent, ID or name");
                var row=Describe(entry,fileLimit);
                Need(row.Parent!=2 || !row.Name.Equals("$RECYCLE.BIN",StringComparison.OrdinalIgnoreCase) &&
                    !row.Name.Equals("System Volume Information",StringComparison.OrdinalIgnoreCase),"reserved root name");
                ChunkPageRead? read=null;
                if(row.Folder)queue.Enqueue((entry,directory.Depth+1));
                else
                {
                    files++;
                    if(row.Length>0)streams++;
                    bytes=checked(bytes+row.Length);
                    read=new Payload(catalog,entry,review).Read;
                }
                Need(rows.TryAdd(row.Id,new(row.Id,row.Parent,entry.OriginalName,row.Length,read,
                    row.Created,row.Modified,row.Changed,row.Accessed)),"duplicate inode");
            }
        }
        var stats=catalog.Stats;
        Need(stats.RegularInodes==files && stats.VisibleFiles==files && stats.ReadableFiles==files &&
            stats.VisibleBytes==bytes && stats.Folders==rows.Count-files && catalog.Volume.FileCount==(ulong)files &&
            catalog.Volume.DirectoryCount==(ulong)stats.Folders && catalog.Allocations.Records==streams &&
            catalog.Allocations.Matched==streams && review.ComparedStreams==streams,"incomplete tree or extra streams");
        catalog.Verify(true,cancel);
        Check(selection,catalog);
        Need(ReferenceEquals(review,catalog.SpaceReview),"allocation review changed");
        cancel.ThrowIfCancellationRequested();
        return rows.Values.ToArray();
    }

    // Do not retain the extraction cancellation token or a path that could
    // resolve to a different file after a rename or a new selection.
    sealed class Payload(Catalog catalog,Entry entry,SpaceReview review)
    {
        void Current()=>Need(!catalog.Faulted && !catalog.NeedsAttention && ReferenceEquals(review,catalog.SpaceReview)
            && entry.Readable && entry.Attributes.Count==0 && !entry.NeedsNameReview,"source no longer available");

        internal int Read(long offset,Span<byte> destination)
        {
            try
            {
                Current();
                if(offset<0 || offset>entry.Length-destination.Length)throw new ArgumentOutOfRangeException(nameof(offset));
                catalog.Read(entry,offset,destination);
                Current();
                return destination.Length;
            }
            catch{destination.Clear();throw;}
        }
    }
}

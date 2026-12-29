using Apfs.Mount;
using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

// One complete namespace. A directory has length zero and no provider.
// Empty files still carry a provider, but never cause a read or an extent.
internal sealed record ChunkItem(ulong Id,ulong Parent,string Name,long Length,ChunkPageRead? Read,
    ulong Created,ulong Modified,ulong Changed,ulong Accessed);

// Input to the multi-chunk transaction compiler. Stores no history
// chain. Only current nonempty extents retain the caller's pinned providers.
internal sealed class ChunkCatalog
{
    const ulong IdMask=(1UL<<60)-1;
    const int B=ChunkLayout.BlockSize,Reserve=16;
    readonly int mib;
    internal long Xid {get;}
    internal ulong Created {get;}
    internal ulong Modified {get;}
    internal ulong RootChanged {get;}
    internal ulong NextObjectId {get;}
    internal IReadOnlyList<FreshItem> Items {get;}
    internal IReadOnlyList<ChunkPageExtent> Extents {get;}
    internal FreshCatalog Catalog {get;}

    ChunkCatalog(int mib,long xid,ulong created,ulong modified,ulong rootChanged,
        FreshItem[] items,List<ChunkPageExtent> extents,FreshCatalog catalog)
    {
        this.mib=mib;
        Xid=xid;
        Created=created;
        Modified=modified;
        RootChanged=rootChanged;
        Items=Array.AsReadOnly(items);
        Extents=extents.AsReadOnly();
        Catalog=catalog;
        NextObjectId=catalog.NextObjectId;
    }

    static void Need(bool ok,string why)
    {
        if(!ok)throw new InvalidDataException("APFS multi-chunk catalog: "+why);
    }

    internal static ChunkCatalog Build(ChunkLayout layout,long xid,ulong created,ulong modified,
        ChunkCatalog? prior,IReadOnlyList<ChunkItem> entries)=>
        Compile(layout,xid,created,modified,prior,entries,null);

    // Only the first surviving main slot has no full predecessor. Deleted
    // high IDs and an unchanged root can both predate that slot. The caller
    // still has to check the encoded bytes, counters and all later transitions.
    internal static ChunkCatalog RestoreFirst(ChunkLayout layout,long xid,ulong created,
        ReopenSource.ChunkRevision history)=>
        Compile(layout,xid,created,history.Modified,null,history.Rows,history);

    static ChunkCatalog Compile(ChunkLayout layout,long xid,ulong created,ulong modified,
        ChunkCatalog? prior,IReadOnlyList<ChunkItem> entries,ReopenSource.ChunkRevision? boundary)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(entries);
        Need(boundary!=null?xid>=3 && prior==null:
            xid>=2 && xid-1==(prior?.Xid??1) &&
            (prior==null || prior.mib==layout.MiB && prior.Created==created),"wrong predecessor or profile");
        Need(created>0 && modified>=(prior?.Modified??created) && modified<=long.MaxValue-2,"transaction time");
        int count=entries.Count;
        Need(count is >=0 and <=1536,"entry count");
        int remaining=layout.VolumeWidth-Reserve-count;
        Need(remaining>=0,"volume quota");
        var old=prior?.Items.ToDictionary(x=>x.Id)??[];
        ulong floor=prior?.NextObjectId??16,high=floor;
        var byId=new SortedDictionary<ulong,ChunkItem>();
        var names=new Dictionary<ulong,HashSet<string>>();
        for(int i=0;i<count;i++)
        {
            var row=entries[i];
            if(row==null || row.Id is <16 or >=IdMask || !byId.TryAdd(row.Id,row))
                throw new InvalidDataException("APFS multi-chunk catalog: duplicate or invalid object ID.");
            if(old.TryGetValue(row.Id,out var was))
                Need(was.Folder==(row.Read==null),"file/directory change");
            else Need(row.Id>=floor,"retired or skipped object ID");
            high=Math.Max(high,row.Id+1);
            if(!names.TryGetValue(row.Parent,out var siblings))
                names.Add(row.Parent,siblings=new(StringComparer.OrdinalIgnoreCase));
            Need(row.Name is {Length:>0 and <=120} && WorkspaceManifest.ValidName(row.Name) &&
                row.Name.IsNormalized() && siblings.Add(row.Name),"invalid or ambiguous name");
            // Bound before rounding, including malicious Int64 lengths.
            Need(row.Length>=0 && (row.Length==0 || row.Read!=null) &&
                row.Length<=(long)remaining*B,"directory length or payload quota");
            remaining-=(int)((row.Length+B-1)/B);
        }

        var items=new FreshItem[count];
        int index=0;
        foreach(var row in byId.Values)
        {
            int depth=1;
            for(ulong parent=row.Parent;parent!=2;)
            {
                if(++depth>32 || !byId.TryGetValue(parent,out var folder) || folder.Read!=null)
                    throw new InvalidDataException("APFS multi-chunk catalog: missing, invalid or deep parent.");
                parent=folder.Parent;
            }
            items[index++]=new(row.Id,row.Parent,row.Name,row.Read==null,row.Length,
                row.Created,row.Modified,row.Changed,row.Accessed);
        }
        static IEnumerable<(ulong Id,string Name)> Children(IEnumerable<FreshItem> rows)=>
            rows.Where(row=>row.Parent==2).Select(row=>(row.Id,row.Name));
        ulong changed=Children(prior?.Items??[]).SequenceEqual(Children(items))?prior?.RootChanged??created:modified;
        if(boundary!=null)
        {
            Need(high<=boundary.Next && boundary.Next<=IdMask && created<=boundary.RootChanged &&
                boundary.RootChanged<=modified,"initial anchored inode IDs or root time");
            high=boundary.Next;
            changed=boundary.RootChanged;
        }
        int first=layout.VolumeStart(xid);
        var catalog=Encode(items,first,created,changed,high);
        var extents=new List<ChunkPageExtent>();
        int next=first;
        foreach(var row in byId.Values)
        {
            if(row.Length==0)continue;
            Need(catalog.DataStarts.TryGetValue(row.Id,out ulong block) && block==(ulong)next,
                "inconsistent extent position");
            extents.Add(new(next,row.Length,row.Read!));
            next+=checked((int)((row.Length+B-1)/B));
        }
        Need(catalog.DataBlocks==(ulong)(next-first) && catalog.DataStarts.Count==extents.Count &&
            catalog.Extents.Length==extents.Count && next-first+count+remaining==layout.VolumeWidth-Reserve &&
            layout.InMainArea(first,layout.VolumeWidth),"inconsistent payload coverage");
        return new(layout.MiB,xid,created,modified,changed,items,extents,catalog);
    }

    // FreshCatalog accepts dense IDs. As in VolumeTransaction.Identity, rank
    // in ascending real-ID order to preserve key order and allocation order,
    // then restore every private ID, parent, drec child and physical owner.
    static FreshCatalog Encode(FreshItem[] items,int first,ulong created,ulong changed,ulong nextId)
    {
        var rank=items.Select((row,i)=>(row.Id,Dense:16UL+(ulong)i)).ToDictionary(x=>x.Id,x=>x.Dense);
        ulong Real(ulong dense)=>dense switch
        {
            1 or 2 or 3=>dense,
            >=16 when dense-16<(ulong)items.Length=>items[(int)(dense-16)].Id,
            _=>throw new InvalidDataException("APFS multi-chunk catalog: unknown encoded object ID.")
        };
        void Restore(Span<byte> field)=>WriteUInt64LittleEndian(field,Real(ReadUInt64LittleEndian(field)));
        var compact=items.Select(row=>row with{Id=rank[row.Id],Parent=row.Parent==2?2:rank[row.Parent]});
        var catalog=FreshCatalog.Build(compact,(ulong)first,created);
        foreach(var row in catalog.Records)
        {
            ulong tag=ReadUInt64LittleEndian(row.Key);
            ulong id=Real(tag&IdMask);
            WriteUInt64LittleEndian(row.Key,(tag&~IdMask)|id);
            switch(tag>>60)
            {
                case 3:
                    Restore(row.Value);
                    Restore(row.Value.AsSpan(8));
                    Need(ReadUInt64LittleEndian(row.Value.AsSpan(8))==id,"private stream ID");
                    if(id==2)
                    {
                        WriteUInt64LittleEndian(row.Value.AsSpan(24),changed);
                        WriteUInt64LittleEndian(row.Value.AsSpan(32),changed);
                    }
                    break;
                case 9:Restore(row.Value);break;
                case 6 or 8:break;
                default:throw new InvalidDataException("APFS multi-chunk catalog: unknown record type.");
            }
        }
        var starts=catalog.DataStarts.ToDictionary(p=>Real(p.Key),p=>p.Value);
        foreach(var extent in catalog.Extents)
        {
            var field=extent.Value.AsSpan(8);
            Restore(field);
            Need(starts.TryGetValue(ReadUInt64LittleEndian(field),out ulong start) &&
                start==(ReadUInt64LittleEndian(extent.Key)&IdMask),"extent ownership");
        }
        return catalog with{NextObjectId=nextId,DataStarts=starts};
    }
}

using Apfs.Mount;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

// Complete ordinary-file namespace at one revision. Null means directory.
// All four times are exact APFS Unix nanoseconds, supplied by the caller.
internal sealed record VolumeRevision(ulong Id,ulong Parent,string Name,byte[]? Data,
    ulong Created,ulong Modified,ulong Changed,ulong Accessed);

internal sealed partial class VolumeTransaction
{
    readonly bool explicitIds;
    internal ulong NextObjectId {get;}
    internal static VolumeTransaction Start(int mib,VolumeRevision[] entries)=>Start(VolumeOrigin.Fixture(mib),entries);
    internal static VolumeTransaction Start(VolumeOrigin origin,VolumeRevision[] entries,ulong? modified=null)=>
        new(null,origin,null,entries,modified);
    internal VolumeTransaction Next(VolumeRevision[] entries,ulong? modified=null)=>new(this,Origin,null,entries,modified);

    const ulong IdMask=(1UL<<60)-1;
    Input Explicit(VolumeTransaction? older,VolumeRevision[] entries)
    {
        Need(entries.Length<=1536,"entry count");
        var prior=older?.items.ToDictionary(x=>x.Id)??[];
        ulong floor=older?.NextObjectId??16,high=floor;
        var byId=new SortedDictionary<ulong,VolumeRevision>();
        var names=new Dictionary<ulong,HashSet<string>>();
        foreach(var row in entries)
        {
            if(row==null || row.Id is <16 or >=IdMask || !byId.TryAdd(row.Id,row))
                throw new InvalidDataException("APFS cycle: duplicate or unsupported object ID.");
            // Missing lower numbers, including skipped IDs and objects deleted
            // before the current checkpoint window, stay unavailable forever.
            if(prior.TryGetValue(row.Id,out var old))
                Need(old.Folder==(row.Data==null),"object type change");
            else Need(row.Id>=floor,"retired object ID");
            high=Math.Max(high,row.Id+1);
            if(!names.TryGetValue(row.Parent,out var siblings))
                names.Add(row.Parent,siblings=new(StringComparer.OrdinalIgnoreCase));
            Need(row.Name is {Length:>0 and <=120} && WorkspaceManifest.ValidName(row.Name) &&
                row.Name.IsNormalized() && siblings.Add(row.Name),"unsupported or ambiguous name");
        }

        int remaining=blocks-first;
        var bodies=new Dictionary<ulong,byte[]>();
        var current=new List<FreshItem>(byId.Count);
        foreach(var row in byId.Values)
        {
            int depth=1;
            for(ulong parent=row.Parent;parent!=2;)
            {
                if(++depth>32 || !byId.TryGetValue(parent,out var directory) || directory.Data!=null)
                    throw new InvalidDataException("APFS cycle: missing, non-directory, cyclic or deep parent.");
                parent=directory.Parent;
            }
            if(row.Data is {Length:>0} data)
            {
                Need(data.Length<=remaining*B,"payload budget");
                remaining-=(data.Length+B-1)/B;
                bodies.Add(row.Id,data.ToArray());
            }
            current.Add(new(row.Id,row.Parent,row.Name,row.Data==null,row.Data?.Length??0,
                row.Created,row.Modified,row.Changed,row.Accessed));
        }
        static IEnumerable<(ulong Id,string Name)> RootChildren(IEnumerable<FreshItem> rows)
            =>rows.Where(i=>i.Parent==2).Select(i=>(i.Id,i.Name));
        bool same=RootChildren(older?.items??[]).SequenceEqual(RootChildren(current));
        var ordered=current.ToArray();
        return new(ordered,bodies,same?older?.rootChanged??Created:Modified,StableCatalog(ordered,high));
    }

    FreshCatalog StableCatalog(FreshItem[] ordered,ulong nextId)
    {
        // FreshCatalog accepts dense IDs. Assign those *only* for encoding,
        // in ascending real ID order. This strictly increasing bijection
        // preserves tree order, name hashes and physical allocation order.
        var rank=ordered.Select((row,i)=>(row.Id,Index:16UL+(ulong)i)).ToDictionary(x=>x.Id,x=>x.Index);
        ulong Real(ulong id)=>id switch
        {
            1 or 2 or 3=>id,
            >=16 when id-16<(ulong)ordered.Length=>ordered[(int)(id-16)].Id,
            _=>throw new InvalidDataException("APFS cycle: unknown encoded object ID.")
        };
        var compact=ordered.Select(row=>row with{Id=rank[row.Id],Parent=row.Parent==2?2:rank[row.Parent]});
        var catalog=FreshCatalog.Build(compact,(ulong)first,Created);
        foreach(var row in catalog.Records)
        {
            ulong tag=U64(row.Key,0);
            ulong id=Real(tag&IdMask);
            W64(row.Key,0,(tag&~IdMask)|id);
            switch(tag>>60)
            {
                case 3: // inode: parent and private data-stream identifier
                    W64(row.Value,0,Real(U64(row.Value,0)));
                    Need(Real(U64(row.Value,8))==id,"unexpected private ID");
                    W64(row.Value,8,id);
                    break;
                case 9: // drec: referenced child in the value
                    W64(row.Value,0,Real(U64(row.Value,0)));
                    break;
                case 6 or 8: // stream and file extent: ID in the key only
                    break;
                default:throw new InvalidDataException("APFS cycle: unsupported catalog record.");
            }
        }
        var data=catalog.DataStarts.ToDictionary(p=>Real(p.Key),p=>p.Value);
        foreach(var extent in catalog.Extents)
        {
            ulong owner=Real(U64(extent.Value,8));
            Need(data.TryGetValue(owner,out ulong physical) && physical==(U64(extent.Key,0)&IdMask),
                "extent owner or physical address");
            W64(extent.Value,8,owner);
        }
        return catalog with{NextObjectId=nextId,DataStarts=data};
    }
}

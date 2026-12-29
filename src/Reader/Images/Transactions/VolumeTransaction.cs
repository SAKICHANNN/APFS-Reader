using Apfs.Mount;
using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

// Transactions descended from a freshly generated blank image.
// No file, block device or caller-provided source image can be selected.
// IDs start at 16 in array order. Null = directory, [] = zero-byte file.
internal sealed record VolumeEntry(ulong Parent,string Name,byte[]? Data);

internal enum PublicationStage { Blank,Retired,Payload,Objects,Space,Map,Checkpoint,Clean }

internal sealed partial class VolumeTransaction
{
    const int B=SingleChunkLayout.BlockSize;
    const ulong RootOid=SingleChunkLayout.RootOid;
    readonly SingleChunkLayout layout;
    int First=>layout.First;
    readonly byte[] seed,work;
    readonly int blocks,first,dataEnd,plannedEnd;
    int next;
    readonly Frame[] frames;
    enum Policy { Capped,Continuous,Volume }
    readonly Policy policy;
    readonly FreshItem[] items;
    readonly Dictionary<ulong,ulong> starts;
    readonly ulong rootChanged;
    internal int Generation {get;}
    ulong Xid=>(ulong)Generation;
    internal VolumeOrigin Origin {get;}
    ulong Created=>Origin.Created;
    internal ulong Modified {get;}
    Frame Prior=>frames[^2];
    Frame Current=>frames[^1];

    // A blank-stage snapshot and a recovery rollback can expose XIDs
    // G-1..G-3. The oldest free queues still refer to G-4 and G-5.
    // Retain exactly those five prior ranges plus this transaction.
    const int History=6;
    internal int RetainedFrameCount=>frames.Length;
    Frame At(int generation)
    {
        int offset=Generation-generation;
        Need(offset>=0 && offset<frames.Length,"generation outside allocation history");
        var frame=frames[^(offset+1)];
        Need(frame.Number==generation,"missing historical generation");
        return frame;
    }

    readonly record struct Frame(int Number,int Start,int End,SingleChunkLayout Layout)
    {
        internal int Map=>Layout.Map(Number);
        internal int Data=>Layout.Data(Number);
        internal int Slot=>Layout.Slot(Number);
        internal int Cib=>Layout.Cib(Number);
        internal int Header=>End-3;
    }

    internal VolumeTransaction Advance(VolumeEntry[] entries,ulong? modified=null)=>new(this,Origin,entries,null,modified);

    // Explicit opt-in at creation only. Next inherits this policy without
    // adopting a caller-supplied XID, predecessor image or allocation map.
    internal static VolumeTransaction StartContinuous(VolumeOrigin origin,VolumeRevision[] entries,ulong? modified=null)=>
        new(null,origin,null,entries,modified,Policy.Continuous);

    // Long session with a guaranteed per-revision budget and fixed slots.
    // Only a new blank chain can choose this policy. Next preserves it.
    internal static VolumeTransaction StartVolume(VolumeOrigin origin,VolumeRevision[] entries,ulong? modified=null)=>
        new(null,origin,null,entries,modified,Policy.Volume);

    internal static int NextGeneration(int previous,bool continuous)
    {
        Need(previous>=1 && previous<(continuous?int.MaxValue:64),"generation bound");
        return checked(previous+1);
    }

    // Only VolumeOrigin.ForLarge opts into a 64 or 128 MiB working set.
    internal VolumeTransaction(int mib,VolumeEntry[] entries):this(VolumeOrigin.Fixture(mib),entries){}
    internal VolumeTransaction(VolumeOrigin origin,VolumeEntry[] entries,ulong? modified=null):
        this(null,origin,entries,null,modified){}

    VolumeTransaction(VolumeTransaction? older,VolumeOrigin origin,VolumeEntry[]? entries,VolumeRevision[]? revisions,
        ulong? modified,Policy initial=Policy.Capped)
    {
        Origin=VolumeOrigin.Checked(origin);
        Need(older==null || Origin==older.Origin,"changed origin");
        layout=older?.layout??SingleChunkLayout.For(Origin.MiB);
        blocks=layout.Blocks;
        policy=older?.policy??initial;
        Generation=NextGeneration(older?.Generation??1,policy!=Policy.Capped);
        ulong priorTime=older?.Modified??Created;
        Modified=modified??(priorTime+1_000_000_000);
        Need(Modified>=priorTime && Modified<=long.MaxValue-2,"backdated or unrepresentable transaction time");
        frames=new Frame[Math.Min(Generation,History)];
        if(older==null)frames[0]=new(1,layout.Catalog,First,layout);
        else older.frames.AsSpan(older.frames.Length-(frames.Length-1)).CopyTo(frames.AsSpan(0,frames.Length-1));
        // Size the complete run at a provisional base. No addresses are
        // published until there is room for both streams and metadata.
        first=First;
        explicitIds=revisions!=null;
        if(policy==Policy.Volume)CheckVolumeInput(revisions);
        var input=revisions==null?Legacy(older,entries!):Explicit(older,revisions);
        items=input.Items;
        var payloads=input.Payloads;
        rootChanged=input.RootChanged;
        var catalog=input.Catalog;
        NextObjectId=catalog.NextObjectId;
        Need(NextObjectId>=(older?.NextObjectId??16) && items.All(item=>item.Id<NextObjectId),"next file ID");
        seed=older?.work??Blank(Origin);
        int pages=MainPages(catalog);
        if(policy==Policy.Volume)
        {
            // Recheck the detached catalog, not only the input arrays.
            Need(catalog.DataBlocks+(ulong)items.Length<=(ulong)PayloadPages(layout.MiB),"volume quota");
            Need(pages-(int)catalog.DataBlocks<=items.Length+MetadataReserve,"volume metadata budget");
        }
        next=first=SelectRun(pages);
        Need(layout.InMainArea(first,pages),"main run outside profile");
        plannedEnd=checked(first+pages);
        if(first!=First && catalog.DataBlocks!=0)
            catalog=explicitIds?StableCatalog(items,NextObjectId):FreshCatalog.Build(items,(ulong)first,Created);
        starts=catalog.DataStarts;
        // Preserve creation/access and private-dir. Only touch root on a membership change.
        var root=catalog.Records.Single(r=>U64(r.Key,0)==((3UL<<60)|2)).Value;
        W64(root,24,rootChanged);
        W64(root,32,rootChanged);
        work=seed.ToArray();
        Begin();
        foreach(var (id,data) in payloads.OrderBy(p=>p.Key))
        {
            int count=(data.Length+B-1)/B;
            int at=Reserve(count);
            Need(catalog.DataStarts[id]==(ulong)at,"unexpected extent");
            var destination=work.AsSpan(at*B,count*B);
            data.CopyTo(destination);
            destination[data.Length..].Clear(); // never expose stale data in a reused final page
        }
        dataEnd=next;
        Need((ulong)(dataEnd-first)==catalog.DataBlocks && catalog.DataStarts.Count==payloads.Count,
            "unaccounted stream");
        var fs=ImageTree.Plan(ImageTreeKind.Catalog,catalog.Records);
        ulong nextOid=U64(Page(0),88);
        var ids=Enumerable.Range(0,fs.PageCount).Select(i=>i==0?RootOid:nextOid+(ulong)i-1).ToArray();
        int firstNode=Tree(fs,ImageTreeKind.Catalog,ids);
        int refs=Tree(ImageTree.Plan(ImageTreeKind.ExtentRef,catalog.Extents),ImageTreeKind.ExtentRef);
        int volumeMap=Map(Prior.Header-1,ids.Select((oid,i)=>Mapping(oid,firstNode+i)));
        int volume=Volume(volumeMap,refs,catalog);
        int containerMap=Map(Prior.End-1,[Mapping(SingleChunkLayout.VolumeId,volume)]);
        Need(next==plannedEnd,"main allocation changed after sizing");
        frames[^1]=new(Generation,first,next,layout);
        Space();
        Publish(containerMap,nextOid+(ulong)ids.Length-1);
        Need(Snapshot(PublicationStage.Clean).AsSpan().SequenceEqual(work),"unexpected changes outside write set");
    }

    readonly record struct Input(FreshItem[] Items,Dictionary<ulong,byte[]> Payloads,ulong RootChanged,FreshCatalog Catalog);

    Input Legacy(VolumeTransaction? older,VolumeEntry[] entries)
    {
        Need(entries is {Length:>0 and <=1536} && older?.explicitIds!=true &&
            entries.Length>=(older?.items.Length??0),"entry count, explicit IDs or unsupported removal");
        var items=new FreshItem[entries.Length];
        var names=new Dictionary<ulong,HashSet<string>>{{2,new(StringComparer.OrdinalIgnoreCase)}};
        var depths=new Dictionary<ulong,int>{{2,0}};
        var payloads=new Dictionary<ulong,byte[]>();
        int remaining=blocks-first;
        var touched=new HashSet<ulong>();
        for(int index=0;index<entries.Length;index++)
        {
            var row=entries[index];
            if(row==null || !names.TryGetValue(row.Parent,out var siblings))
                throw new InvalidDataException("APFS transaction: unknown parent.");
            var name=row.Name;
            Need(name is {Length:>0 and <=120} && WorkspaceManifest.ValidName(name) && name.IsNormalized() &&
                siblings.Add(name) && depths[row.Parent]<32,"unsupported depth, duplicate or aliased name");
            ulong id=16+(ulong)index;
            if(row.Data==null)
            {
                names.Add(id,new(StringComparer.OrdinalIgnoreCase));
                depths.Add(id,depths[row.Parent]+1);
            }
            else if(row.Data.Length!=0)
            {
                Need(row.Data.Length<=remaining*B,"payload budget");
                remaining-=(row.Data.Length+B-1)/B;
                payloads.Add(id,row.Data.ToArray());
            }
            var item=new FreshItem(id,row.Parent,name,row.Data==null,row.Data?.Length??0,Modified,Modified,Modified,Modified);
            if(older!=null && index<older.items.Length)
            {
                var was=older.items[index];
                Need(was.Folder==item.Folder,"file/directory conversion");
                bool moved=was.Name!=name || was.Parent!=item.Parent;
                if(moved){touched.Add(was.Parent);touched.Add(item.Parent);}
                bool changed=was.Length!=item.Length || item.Length>0 &&
                    !older.work.AsSpan(checked((int)older.starts[id])*B,(int)item.Length).SequenceEqual(payloads[id]);
                item=item with{Created=was.Created,Accessed=was.Accessed,
                    Modified=changed?Modified:was.Modified,Changed=changed || moved?Modified:was.Changed};
            }
            else touched.Add(item.Parent);
            items[index]=item;
        }

        foreach(ulong id in touched.Where(id=>id!=2))
        {
            int index=checked((int)id-16);
            items[index]=items[index] with{Modified=Modified,Changed=Modified};
        }
        ulong rootChanged=touched.Contains(2)?Modified:older?.rootChanged??Created;
        var catalog=FreshCatalog.Build(items,(ulong)first,Created);
        return new(items,payloads,rootChanged,catalog);
    }

    internal static string BlankSha256(int mib)=>BlankSha256(VolumeOrigin.Fixture(mib));
    internal static string BlankSha256(VolumeOrigin origin)=>Digest(Blank(VolumeOrigin.Checked(origin)));

    static byte[] Blank(VolumeOrigin origin)
    {
        using var blank=new FreshImage(origin.MiB,origin.Container,origin.Volume,origin.Label,origin.Created,[],
            static (_,_,_)=>throw new InvalidOperationException("Unexpected stream on blank image."));
        var geometry=SingleChunkLayout.For(origin.MiB);
        geometry.ValidateBlank(blank);
        var bytes=new byte[checked((int)blank.Length)];
        blank.Read(0,bytes);
        Need(!bytes.AsSpan(geometry.First*B).ContainsAnyExcept((byte)0),"non-blank allocation area");
        return bytes;
    }

    // Expose detached, reproducible memory states. In particular the new
    // descriptor makes XID 2 selectable *before* block zero is refreshed.
    internal byte[] Snapshot(PublicationStage stage)
    {
        Need(!anchorOnly,"接续底本不能导出旧事务快照。");
        Need(Enum.IsDefined(stage),"publication stage");
        var image=seed.ToArray();
        void Copy(int start,int count=1)=>work.AsSpan(start*B,count*B).CopyTo(image.AsSpan(start*B));
        if(stage>=PublicationStage.Retired && Generation>=4)Copy(frames[^4].Map+1);
        if(stage>=PublicationStage.Payload)Copy(first,dataEnd-first);
        if(stage>=PublicationStage.Objects)Copy(dataEnd,next-dataEnd);
        if(stage>=PublicationStage.Space){Copy(Current.Cib,2);Copy(Current.Slot);Copy(Current.Data,4);}
        if(stage>=PublicationStage.Map)Copy(Current.Map);
        if(stage>=PublicationStage.Checkpoint)Copy(Current.Map+1);
        if(stage==PublicationStage.Clean)Copy(0);
        VerifyFrames(image,stage>=PublicationStage.Checkpoint?Generation:Generation-1,
            Math.Max(1,Generation-(stage==PublicationStage.Blank?3:2)));
        return image;
    }

    int Reserve(int count)
    {
        Need(count>0 && count<=plannedEnd-next,"main allocation exceeded plan");
        int start=next;
        next+=count;
        return start;
    }

    int Tree(ImageTree plan,ImageTreeKind kind,ulong[]? virtualIds=null)
    {
        int start=Reserve(plan.PageCount);
        var ids=virtualIds??Enumerable.Range(start,plan.PageCount).Select(i=>(ulong)i).ToArray();
        var encoded=plan.Encode(Xid,ids);
        var pages=new Dictionary<ulong,byte[]>();
        for(int i=0;i<ids.Length;i++)
        {
            encoded[ids[i]].CopyTo(Page(start+i));
            pages.Add(ids[i],Page(start+i).ToArray());
        }
        var actual=ImageTree.Decode(kind,ids[0],Xid,pages).Records;
        var expected=plan.Records;
        Need(actual.Length==expected.Length && actual.Zip(expected).All(pair=>
            pair.First.Key.AsSpan().SequenceEqual(pair.Second.Key) &&
            pair.First.Value.AsSpan().SequenceEqual(pair.Second.Value)),"tree roundtrip");
        return start;
    }

    ImageTreeRecord Mapping(ulong id,int address)
    {
        var key=new byte[16];
        var value=new byte[16];
        W64(key,0,id);W64(key,8,Xid);
        W32(value,4,B);W64(value,8,(ulong)address);
        return new(key,value);
    }

    int Map(int template,IEnumerable<ImageTreeRecord> rows)
    {
        int root=Tree(ImageTree.Plan(ImageTreeKind.ObjectMap,rows),ImageTreeKind.ObjectMap);
        int address=Reserve(1);
        var header=Clone(template,address);
        W64(header,48,(ulong)root);
        Seal(header);
        return address;
    }

    int Volume(int map,int refs,FreshCatalog catalog)
    {
        int address=Reserve(1);
        var p=Clone(Prior.Header,address);
        // The shared empty snapshot tree stays live in every generation.
        // The old APSB and container OMAP are not volume-owned.
        ulong added=(ulong)(address-first),removed=U64(p,88)-1;
        W64(p,64,Modified+2);
        W64(p,88,added+1);
        W64(p,128,(ulong)map);
        W64(p,144,(ulong)refs);
        W64(p,176,catalog.NextObjectId);
        W64(p,184,catalog.Files);
        W64(p,192,catalog.Directories);
        W64(p,224,U64(p,224)+added);
        W64(p,232,U64(p,232)+removed);
        W64(p,256,Modified);
        p.Slice(320,7*48).CopyTo(p[368..]);
        if(policy==Policy.Volume)
        {
            p.Slice(320,32).Clear();
            "APFS Reader"u8.CopyTo(p[320..]);
        }
        else "APFS Reader cycle lab"u8.CopyTo(p[320..]); // deterministic legacy fixtures
        W64(p,352,Modified+1);W64(p,360,Xid);
        Seal(p);
        return address;
    }

    Span<byte> Page(int n)=>work.AsSpan(n*B,B);
    Span<byte> Clone(int from,int to)
    {
        var copy=Page(to);
        Need(from!=to,"overlapping copy");
        Page(from).CopyTo(copy);
        if((ReadUInt32LittleEndian(copy[24..])&0x40000000)!=0)W64(copy,8,(ulong)to);
        W64(copy,16,Xid);
        return copy;
    }

    static void Need(bool ok,string reason)
    {
        if(!ok)throw new InvalidDataException("APFS cycle: "+reason);
    }

    static ulong U64(ReadOnlySpan<byte> b,int at)=>ReadUInt64LittleEndian(b[at..]);
    static void W16(Span<byte> b,int at,int v)=>WriteUInt16LittleEndian(b[at..],checked((ushort)v));
    static void W32(Span<byte> b,int at,int v)=>WriteUInt32LittleEndian(b[at..],checked((uint)v));
    static void W64(Span<byte> b,int at,ulong v)=>WriteUInt64LittleEndian(b[at..],v);

    static void Seal(Span<byte> p)
    {
        const ulong m=uint.MaxValue;
        ulong a=0,b=0;
        for(int i=8;i<B;i+=4)
        {
            a+=ReadUInt32LittleEndian(p[i..]);
            b+=a;
        }
        ulong lo=m-(a+b)%m;
        W64(p,0,lo|((m-(a+lo)%m)<<32));
    }
}

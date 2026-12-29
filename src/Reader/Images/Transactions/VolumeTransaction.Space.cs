using Apfs.Mount;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class VolumeTransaction
{
    const int VolumeSlots=6,MetadataReserve=16;
    static int SlotPages(SingleChunkLayout g)=>(g.Limit-g.First)/VolumeSlots;
    int VolumeStart(int xid)=>checked(First+(xid-2)%VolumeSlots*SlotPages(layout));

    // Charge one page per ordinary node and ceil(length/4096) per file.
    // For N nodes and <=120 UTF-16 units per name (<=360 UTF-8 bytes):
    //   Catalog: <=4N+4 rows, <=520 bytes each before the TOC (inode
    //   8+104+368+40). Seven rows fit even a root. Index keys <=373
    //   bytes allow ten children. Any split index level has mean fanout
    //   >=5: full groups of >=10, possibly shifting one to the tail,
    //   or a footer-only split of >=11 children into two groups.
    //   Thus C <= 5/4 * ceil((4N+4)/7) + 1 <= 3N/4 + 4 catalog pages.
    //   Ref and volume OMAP leaves each fit >=100 rows (even as roots),
    //   with the same index bound: together <= (N+C)/80 + 5 pages.
    //   Add four fixed pages per MainPages. Total <= N+14. Reserve 16
    //   and still verify the actual encoding before any slot is used.
    internal static int PayloadPages(int mib)=>SlotPages(SingleChunkLayout.For(mib))-MetadataReserve;

    void CheckVolumeInput(VolumeRevision[]? entries)
    {
        Need(entries is {Length:<=1536},"volume requires explicit IDs within the entry bound");
        int left=PayloadPages(layout.MiB)-entries!.Length;
        Need(left>=0,"volume quota");
        foreach(var entry in entries)
        {
            if(entry?.Data is not {} body)continue; // Explicit validates the record itself.
            left-=(int)((body.LongLength+B-1)/B);
            Need(left>=0,"volume quota");
        }
    }

    // Only the fixed-width physical address fields change on relocation.
    // Size the real tree shapes, including non-leaf OMAP and catalog pages.
    int MainPages(FreshCatalog catalog)
    {
        int fs=ImageTree.Plan(ImageTreeKind.Catalog,catalog.Records).PageCount;
        int refs=ImageTree.Plan(ImageTreeKind.ExtentRef,catalog.Extents).PageCount;
        int map=ImageTree.Plan(ImageTreeKind.ObjectMap,
            Enumerable.Range(0,fs).Select(i=>Mapping(RootOid+(ulong)i,First+i))).PageCount;
        // Volume OMAP header, APSB, single-entry container OMAP tree and header.
        return checked((int)catalog.DataBlocks+fs+refs+map+4);
    }

    int SelectRun(int pages)
    {
        VerifyFrames(seed,Generation-1,Math.Max(1,Generation-3));
        // Before retiring anything, exclude the union of *all* predecessor
        // bitmaps. VerifyFrames matched each bitmap to its own live objects
        // and free queue. A block free in the latest view alone is not enough.
        int limit=layout.Limit;
        var excluded=new bool[limit];
        foreach(var f in frames.SkipLast(1).TakeLast(3))
        {
            var bits=seed.AsSpan((f.Cib+1)*B,B);
            for(int i=First;i<limit;i++)
                if((bits[i/8]&(1<<(i%8)))!=0)excluded[i]=true;
        }
        if(policy==Policy.Volume)
        {
            int start=VolumeStart(Generation),width=SlotPages(layout);
            Need(pages<=width && layout.InMainArea(start,width),"volume slot overflow");
            Need(!excluded.AsSpan(start,width).Contains(true),"volume slot still claimed");
            return start;
        }
        if(pages<=limit-Prior.End && !excluded.AsSpan(Prior.End,pages).Contains(true))
            return Prior.End;
        int length=0;
        for(int i=First;i<limit;i++)
        {
            length=excluded[i]?0:length+1;
            if(length==pages)return i+1-pages;
        }
        throw new InvalidDataException($"APFS cycle: no safe contiguous run of {pages} main blocks.");
    }

    // Apple File System Reference (2020-06-22), pp. 27–32 and 160–163.
    // Retire the oldest NX descriptor before overwriting its pair in the
    // internal pool. All other writes must avoid every *live* address of
    // both retained views. A deferred address isn't a live object pointer.
    void Begin()
    {
        var target=new Frame(Generation,first,plannedEnd,layout);
        var protectedBlocks=new bool[blocks];
        void Protect(int at,int count)=>protectedBlocks.AsSpan(at,count).Fill(true);
        void Check(int at,int count)=>Need(!protectedBlocks.AsSpan(at,count).Contains(true),"overlap with retained checkpoint");
        Protect(0,1);
        Protect(layout.Snapshot,1);
        foreach(var old in frames.SkipLast(1).TakeLast(2))
        {
            Protect(old.Map,2);
            Protect(old.Data,4);
            Protect(old.Slot,1);
            Protect(old.Cib,2);
        }
        // Independently fence the source's three live generations and
        // their two older deferred generations using allocation history.
        foreach(var old in frames.SkipLast(1).TakeLast(5))
        {
            int extent=old.End-old.Start;
            if(policy==Policy.Volume && old.Number>1)
            {
                int width=SlotPages(layout);
                Need(old.Start==VolumeStart(old.Number) && extent>0 && extent<=width &&
                    layout.InMainArea(old.Start,width),"invalid prior volume slot");
                extent=width;
            }
            Protect(old.Start,extent);
        }
        Check(target.Map,2);
        Check(target.Data,4);
        Check(target.Slot,1);
        Check(target.Cib,2);
        Check(first,policy==Policy.Volume?SlotPages(layout):plannedEnd-first);
        if(Generation>=4)
        {
            int oldest=frames[^4].Map+1;
            Check(oldest,1);
            Page(oldest).Clear();
            VerifyFrames(work,Generation-1,Generation-2);
        }
    }

    readonly record struct Run(int Xid,int Start,int Count);

    // Reconstruct both domains from the reachable generations. XID 1
    // owned two runs around the snapshot tree. Later runs are contiguous. Each run
    // enters the free queue in the first transaction which no longer uses it.
    void Space()
    {
        var bits=Page(Current.Cib+1);
        bits.Clear();
        var pool=Page(Current.Slot);
        pool.Clear();
        int allocated=0;
        static void Mark(Span<byte> bitmap,int start,int count)
        {
            for(int i=start;i<start+count;i++)
            {
                byte mask=(byte)(1<<(i%8));
                Need((bitmap[i/8]&mask)==0,"overlapping allocation");
                bitmap[i/8]|=mask;
            }
        }
        Mark(bits,0,layout.Catalog);
        Mark(bits,layout.Snapshot,1);
        allocated+=layout.Catalog+1;
        List<Run> ip=[],main=[];
        foreach(var f in frames.TakeLast(3))
        {
            Mark(pool,f.Cib-layout.Pool,2);
            if(f!=Current)ip.Add(new(f.Number+1,f.Cib,2));
            if(f.Number==1)
            {
                int before=layout.Snapshot-f.Start,after=f.End-layout.Snapshot-1;
                Mark(bits,f.Start,before);Mark(bits,layout.Snapshot+1,after);
                main.Add(new(2,f.Start,before));main.Add(new(2,layout.Snapshot+1,after));
                allocated+=before+after;
            }
            else
            {
                Mark(bits,f.Start,f.End-f.Start);
                allocated+=f.End-f.Start;
                if(f!=Current)main.Add(new(f.Number+1,f.Start,f.End-f.Start));
            }
        }

        int free=blocks-allocated;
        var cib=Clone(Prior.Cib,Current.Cib);
        W64(cib,40,Xid);
        W32(cib,60,free);
        W64(cib,64,(ulong)(Current.Cib+1));
        Seal(cib);

        Seal(Clone(Prior.Data,Current.Data));
        var sm=Clone(Prior.Data+1,Current.Data+1);
        W64(sm,72,(ulong)free);
        W64(sm,384,(ulong)Current.Cib);
        Queue(Clone(Prior.Data+2,Current.Data+2),sm[200..240],ip);
        Queue(Clone(Prior.Data+3,Current.Data+3),sm[240..280],main);

        // Take the head and append the old active slot at the tail. The
        // previous bitmap isn't overwritten on this transition.
        int active=Current.Slot-layout.PoolMap;
        int tail=Prior.Slot-layout.PoolMap;
        Need(U16(sm,320)==active && U16(sm,344)==tail,"IP bitmap rotation");
        W16(sm,320,U16(sm,352+active*2));
        W16(sm,352+U16(sm,322)*2,tail);
        W16(sm,322,tail);
        W64(sm,336,Xid);
        W16(sm,344,active);
        W16(sm,352+active*2,ushort.MaxValue);
        Seal(sm);
    }

    // Single fixed-width root. All runs are longer than one block and
    // have explicit values. This geometry never needs another queue node.
    static void Queue(Span<byte> root,Span<byte> descriptor,List<Run> runs)
    {
        const int keys=56+576,end=B-40;
        int total=0;
        root[56..end].Clear();
        for(int i=0;i<runs.Count;i++)
        {
            var (xid,start,count)=runs[i];
            Need(count>1 && (i==0 || runs[i-1].Xid<xid ||
                runs[i-1].Xid==xid && runs[i-1].Start+runs[i-1].Count<=start),"unordered or short run");
            W16(root,56+4*i,16*i);
            W16(root,58+4*i,8*(i+1));
            W64(root,keys+16*i,(ulong)xid);
            W64(root,keys+16*i+8,(ulong)start);
            W64(root,end-8*(i+1),(ulong)count);
            total+=count;
        }
        W32(root,36,runs.Count);
        W16(root,44,16*runs.Count);
        W16(root,46,end-keys-24*runs.Count);
        W64(root,4080,(ulong)runs.Count);
        Seal(root);
        W64(descriptor,0,(ulong)total);
        W64(descriptor,16,(ulong)runs[0].Xid);
    }

    void Publish(int containerMap,ulong nextOid)
    {
        var cp=Clone(Prior.Map,Current.Map);
        for(int i=0;i<4;i++)W64(cp,72+i*40,(ulong)(Current.Data+i));
        Seal(cp);
        var nx=Clone(Prior.Map+1,Current.Map+1);
        W64(nx,88,nextOid);
        W64(nx,96,Xid+1);
        // Reduce before multiplying, including at the last supported XID.
        W32(nx,128,layout.DescriptorNext(Generation));W32(nx,132,layout.DataNext(Generation));
        W32(nx,136,Current.Map-layout.DescriptorStart);W32(nx,144,Current.Data-layout.DataStart);
        W64(nx,160,(ulong)containerMap);
        // All object pages plus CIB, four ephemeral objects, map and NX.
        ulong checksums=U64(Page(0),984)+(ulong)(next-dataEnd+7);
        W64(nx,984,checksums);
        Seal(nx);
        var clean=Page(0);
        nx.CopyTo(clean);
        W64(clean,984,checksums+1);
        Seal(clean);
    }
}

using Apfs.Core;
using Apfs.Reader.Images;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

// Geometry of controlled, freshly formatted multi-chunk volumes only.
// Addresses are block numbers. All byte offsets must remain 64-bit.
// Apple File System Reference (2020-06-22), pp. 27–32, 40–42, 159–163.
// Ring sizes and queue limits are properties of these FreshImage profiles.
internal sealed class ChunkLayout
{
    internal const int BlockSize=4096,ChunkSize=BlockSize*8,ChunksPerCib=126;
    internal const int Retained=3,VolumeSlots=6;
    internal int MiB {get;}
    internal int Blocks=>MiB*256;
    internal long Length=>(long)MiB<<20;
    internal int Chunks=>(Blocks+ChunkSize-1)/ChunkSize;
    internal int Cibs=>(Chunks+ChunksPerCib-1)/ChunksPerCib;
    internal int DescriptorStart=>1;
    internal int DescriptorCount {get;}
    internal int DataStart=>DescriptorStart+DescriptorCount;
    internal int DataCount {get;}
    internal int PoolMap=>DataStart+DataCount;
    internal int SlotCount=>16;
    internal int Pool=>PoolMap+SlotCount;
    internal int PoolWidth=>Cibs+Chunks;
    internal int PoolCount=>Retained*PoolWidth;
    internal int PoolQueueLimit {get;}
    internal int MainQueueLimit {get;}
    internal int MinEphemeral=>Math.Min(8,MainQueueLimit);
    internal int MaxVolumes=>Math.Min(100,(Blocks+131071)/131072);

    // The initial, empty catalog has eight pages following the pool.
    // Later transactions must derive object positions from the real trees.
    internal int Catalog=>Pool+PoolCount;
    internal int ExtentRefs=>Catalog+1;
    internal int Snapshot=>Catalog+2;
    internal int VolumeMapRoot=>Catalog+3;
    internal int VolumeMap=>Catalog+4;
    internal int Volume=>Catalog+5;
    internal int ContainerMapRoot=>Catalog+6;
    internal int ContainerMap=>Catalog+7;
    internal int First=>Catalog+8;
    internal int InitialFree=>Blocks-First;
    internal int Limit=>Blocks-Math.Max(16,Blocks/100);
    internal int VolumeWidth=>(Limit-First)/VolumeSlots;

    // Each transaction slot retains its own catalog headroom. The rest
    // pays for rounded file data and one page per name, even for a
    // single file on an otherwise empty drive.
    internal int PayloadPages=>VolumeWidth-16;
    internal long MaxFileBytes=>(long)(PayloadPages-1)*BlockSize;

    internal static ChunkLayout For(int mib)=>mib switch
    {
        192=>new(mib,8,316,1,11),
        512=>new(mib,12,388,1,29),
        1024=>new(mib,20,992,1,116),
        4096=>new(mib,35,4112,1,512),
        16384=>new(mib,98,10256,1,512),
        65536=>new(mib,280,27672,3,512),
        _=>throw new InvalidDataException("Unsupported multi-chunk APFS capacity.")
    };

    ChunkLayout(int mib,int descriptors,int data,int poolLimit,int mainLimit)
    {
        MiB=mib;
        DescriptorCount=descriptors;
        DataCount=data;
        PoolQueueLimit=poolLimit;
        MainQueueLimit=mainLimit;
        Need(DescriptorCount>=2*(Retained+1) && DataCount%4==0 && DataCount/4>Retained &&
            SlotCount>Retained && Chunks>1 && Cibs<=5 && PoolCount<=ChunkSize &&
            First<ChunkSize && First<Limit && PayloadPages>1,"profile bounds");
    }

    static int Index(int n,int count)
    {
        if(n<0 || n>=count)throw new ArgumentOutOfRangeException(nameof(n));
        return n;
    }
    internal long Offset(int block)=>(long)Index(block,Blocks)*BlockSize;
    internal int ChunkStart(int chunk)=>Index(chunk,Chunks)*ChunkSize;
    internal int ChunkBlocks(int chunk)=>Math.Min(ChunkSize,Blocks-ChunkStart(chunk));
    internal int CibEntries(int index)=>Math.Min(ChunksPerCib,Chunks-Index(index,Cibs)*ChunksPerCib);

    // Reduce first. A ring of 35 descriptors has 35 distinct map positions.
    // The corresponding NX can wrap to the first descriptor, never to Data.
    static int Ring(long xid,int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(xid);
        return (int)((xid-1)%count);
    }
    internal int Map(long xid)=>DescriptorStart+2*Ring(xid,DescriptorCount)%DescriptorCount;
    internal int Nx(long xid)=>DescriptorStart+(Map(xid)-DescriptorStart+1)%DescriptorCount;
    internal int DescriptorNext(long xid)=>(Nx(xid)-DescriptorStart+1)%DescriptorCount;
    internal int Data(long xid)=>DataStart+4*Ring(xid,DataCount/4);
    internal int DataNext(long xid)=>(Data(xid)-DataStart+4)%DataCount;
    internal int Slot(long xid)=>PoolMap+Ring(xid,SlotCount);

    // Each internal-pool segment has room for every CIB followed by one
    // bitmap per nonempty chunk, packed in chunk order. The bitmap ordinal
    // need not be the chunk index. A zero pointer denotes an empty chunk.
    internal int PoolStart(long xid)=>Pool+PoolWidth*Ring(xid,Retained);
    internal int Cib(long xid,int index)=>PoolStart(xid)+Index(index,Cibs);
    internal int Bitmap(long xid,int ordinal)=>PoolStart(xid)+Cibs+Index(ordinal,Chunks);
    internal int VolumeStart(long xid)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(xid,2);
        return First+VolumeWidth*Ring(xid-1,VolumeSlots);
    }
    // A bounds check only. The allocator must still prove the slot free.
    internal bool InMainArea(int start,int count)=>start>=First && count>0 && count<=Limit-start;

    static void Need(bool ok,string what)
    {
        if(!ok)throw new InvalidDataException("APFS multi-chunk layout: "+what);
    }
    static int U16(ReadOnlySpan<byte> p,int at)=>ReadUInt16LittleEndian(p[at..]);
    static uint U32(ReadOnlySpan<byte> p,int at)=>ReadUInt32LittleEndian(p[at..]);
    static ulong U64(ReadOnlySpan<byte> p,int at)=>ReadUInt64LittleEndian(p[at..]);
    static void Object(ReadOnlySpan<byte> p,ulong id,uint type,uint subtype=0)=>
        Need(Bytes.Valid(p) && U64(p,8)==id && U64(p,16)==1 && U32(p,24)==type && U32(p,28)==subtype,
            "initial checksum or object identity");

    // The typed planner counts all stored pages and has a nonoverlapping
    // prefix allocator. The exact used length, page count and required
    // nonzero pages below exclude additional bodies and spare metadata.
    // This cannot authorize an arbitrary byte source or replace its digest.
    internal void ValidateBlank(FreshImage image)
    {
        Need(image.Length==Length && image.UsedBytes==Offset(First) && image.MetadataPages==17+Cibs,
            "blank size, high water or metadata count");
        Span<byte> page=stackalloc byte[BlockSize],expected=stackalloc byte[BlockSize];
        image.Read(Offset(Volume),page);
        var name=page[704..960];
        int end=name.IndexOf((byte)0);
        Need(end>0,"blank label");
        string label;
        try{label=new UTF8Encoding(false,true).GetString(name[..end]);}
        catch(DecoderFallbackException ex){throw new InvalidDataException("Invalid APFS label.",ex);}
        using var reference=new FreshImage(MiB,image.ContainerId,image.VolumeUuid,label,image.Created,[],
            static (_,_,_)=>throw new InvalidDataException("Unexpected body in blank recipe."));
        foreach(int block in InitialPages())
        {
            image.Read(Offset(block),page);
            ValidateInitialPage(block,page);
            reference.Read(Offset(block),expected);
            Need(page.SequenceEqual(expected),"noncanonical initial page "+block);
        }
    }

    internal IEnumerable<int> InitialPages()
    {
        yield return 0;
        yield return Map(1);
        yield return Nx(1);
        for(int i=0;i<4;i++)yield return Data(1)+i;
        yield return Slot(1);
        for(int i=0;i<Cibs;i++)yield return Cib(1,i);
        yield return Bitmap(1,0);
        for(int block=Catalog;block<First;block++)yield return block;
    }

    // Structural assertions on one active page. ValidateBlank adds exact
    // recipe matching and checks the complete set of pages together.
    internal void ValidateInitialPage(int block,ReadOnlySpan<byte> p)
    {
        Need(p.Length==BlockSize,"page size");
        if(block==0 || block==Nx(1))
        {
            Object(p,1,0x80000001);
            Need(p[32..36].SequenceEqual("NXSB"u8) && U32(p,36)==BlockSize && U64(p,40)==(ulong)Blocks &&
                U64(p,88)==1030 && U64(p,96)==2 && U32(p,104)==DescriptorCount && U32(p,108)==DataCount &&
                U64(p,112)==(ulong)DescriptorStart && U64(p,120)==(ulong)DataStart &&
                U32(p,128)==DescriptorNext(1) && U32(p,132)==DataNext(1) &&
                U32(p,136)==0 && U32(p,140)==2 && U32(p,144)==0 && U32(p,148)==4 &&
                U64(p,152)==1024 && U64(p,160)==(ulong)ContainerMap && U64(p,168)==1025 &&
                U32(p,180)==MaxVolumes && U64(p,184)==1026 &&
                U64(p,1312)==((ulong)MinEphemeral<<32|4UL<<16|1),"container and ring geometry");
        }
        else if(block==Map(1))
        {
            Object(p,(ulong)block,0x4000000c);
            Need(U32(p,32)==1 && U32(p,36)==4,"mapping count");
            ReadOnlySpan<ulong> ids=[1025,1024,1028,1029];
            ReadOnlySpan<uint> types=[0x80000011,0x80000005,0x80000002,0x80000002];
            for(int i=0;i<4;i++)
            {
                int at=40+40*i;
                Need(U32(p,at)==types[i] && U32(p,at+4)==(i<2?0:9) && U32(p,at+8)==BlockSize &&
                    U32(p,at+12)==0 && U64(p,at+16)==0 && U64(p,at+24)==ids[i] &&
                    U64(p,at+32)==(ulong)(DataStart+i),"ephemeral mapping");
            }
        }
        else if(block==DataStart)
        {
            Object(p,1025,0x80000011);
            Need(U64(p,32)==1 && U32(p,64)==1 && U32(p,108)==BlockSize-112,"initial reaper");
        }
        else if(block==DataStart+1)Space(p);
        else if(block==DataStart+2 || block==DataStart+3)
        {
            Object(p,block==DataStart+2?1028UL:1029UL,0x80000002,9);
            Need(U16(p,32)==7 && U16(p,34)==0 && U32(p,36)==0 && U16(p,42)==576 &&
                U16(p,44)==0 && U16(p,46)==3424 && U32(p,4056)==12 && U32(p,4060)==BlockSize &&
                U32(p,4064)==16 && U32(p,4068)==8 && U64(p,4080)==0 && U64(p,4088)==1,"empty queue");
        }
        else if(block==Slot(1))Prefix(p,Cibs+1);
        else if(block>=Pool && block<Pool+Cibs)Group(p,block-Pool);
        else if(block==Bitmap(1,0))Prefix(p,First);
        else if(block>=Catalog && block<First)Tree(block,p);
        else throw new InvalidDataException("Not an active blank page.");
    }

    void Space(ReadOnlySpan<byte> p)
    {
        Object(p,1024,0x80000005);
        Need(U32(p,32)==BlockSize && U32(p,36)==ChunkSize && U32(p,40)==ChunksPerCib &&
            U32(p,44)==507 && U64(p,48)==(ulong)Blocks && U64(p,56)==(ulong)Chunks &&
            U32(p,64)==Cibs && U32(p,68)==0 && U64(p,72)==(ulong)InitialFree &&
            U32(p,80)==384 && U32(p,128)==384+Cibs*8,"chunk counts or CIB offsets");
        Need(U32(p,148)==SlotCount && U64(p,152)==(ulong)PoolCount && U32(p,160)==1 &&
            U32(p,164)==SlotCount && U64(p,168)==(ulong)PoolMap && U64(p,176)==(ulong)Pool &&
            U16(p,320)==1 && U16(p,322)==SlotCount-1 && U32(p,324)==336 && U32(p,328)==344 &&
            U32(p,332)==352 && U64(p,336)==1 && U16(p,344)==0,"internal pool or active slot");
        for(int i=0;i<SlotCount;i++)
            Need(U16(p,352+2*i)==(i==0 || i==SlotCount-1?ushort.MaxValue:i+1),"pool bitmap list");
        for(int i=0;i<Cibs;i++)Need(U64(p,384+8*i)==(ulong)Cib(1,i),"CIB address");
        for(int i=0;i<2;i++)
        {
            int at=200+40*i;
            Need(U64(p,at)==0 && U64(p,at+8)==1028UL+(ulong)i && U64(p,at+16)==0 &&
                U16(p,at+24)==(i==0?PoolQueueLimit:MainQueueLimit),"initial queue");
        }
    }

    void Group(ReadOnlySpan<byte> p,int group)
    {
        Object(p,(ulong)Cib(1,group),0x40000007);
        int n=CibEntries(group);
        Need(U32(p,32)==group && U32(p,36)==n,"CIB identity or width");
        for(int i=0;i<n;i++)
        {
            int at=40+32*i,chunk=group*ChunksPerCib+i;
            int length=ChunkBlocks(chunk),used=chunk==0?First:0;
            Need(U64(p,at)==1 && U64(p,at+8)==(ulong)ChunkStart(chunk) &&
                U32(p,at+16)==length && U32(p,at+20)==length-used &&
                U64(p,at+24)==(chunk==0?(ulong)Bitmap(1,0):0UL),"chunk allocation");
        }
        Need(!p[(40+32*n)..].ContainsAnyExcept((byte)0),"unused CIB entries");
    }

    static void Prefix(ReadOnlySpan<byte> bits,int count)
    {
        int full=count/8;
        Need(!bits[..full].ContainsAnyExcept((byte)255) && bits[full]==(1<<(count%8))-1 &&
            !bits[(full+1)..].ContainsAnyExcept((byte)0),"initial allocated bits or padding");
    }

    void Tree(int block,ReadOnlySpan<byte> p)
    {
        if(block==Volume)
        {
            Object(p,1026,13);
            Need(p[32..36].SequenceEqual("APSB"u8) && U64(p,88)==5 && U64(p,128)==(ulong)VolumeMap &&
                U64(p,136)==1027 && U64(p,144)==(ulong)ExtentRefs && U64(p,152)==(ulong)Snapshot &&
                U64(p,176)==16 && U64(p,184)==0 && U64(p,192)==0 && U64(p,224)==5 && U64(p,232)==0,
                "initial volume trees or counts");
        }
        else if(block==VolumeMap || block==ContainerMap)
        {
            Object(p,(ulong)block,0x4000000b);
            Need(U32(p,32)==(block==ContainerMap?1:0) && U64(p,48)==(ulong)(block-1),"OMAP root");
        }
        else if(block==VolumeMapRoot || block==ContainerMapRoot)
        {
            Object(p,(ulong)block,0x40000002,11);
            bool container=block==ContainerMapRoot;
            Need(U16(p,32)==7 && U32(p,36)==1 && U16(p,42)==448 && U16(p,56)==0 && U16(p,58)==16 &&
                U64(p,504)==(container?1026UL:1027UL) && U64(p,512)==1 && U32(p,4040)==0 &&
                U32(p,4044)==BlockSize && U64(p,4048)==(ulong)(container?Volume:Catalog),"OMAP leaf");
        }
        else
        {
            if(block==Catalog)Object(p,1027,2,14);
            else Object(p,(ulong)block,0x40000002,block==ExtentRefs?15u:16u);
            Need(U32(p,36)==(block==Catalog?4:0),"initial tree count");
        }
    }
}

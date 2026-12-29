using Apfs.Mount;
using Apfs.Core;
using Apfs.Reader.Images;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

// Fixed geometry of the canonical empty FreshImage. Exactly one main
// chunk, one CIB and three CIB/bitmap pairs. Never infer a writable layout
// from pointer fields in a candidate image. All ends below are exclusive.
internal sealed class SingleChunkLayout
{
    internal const int BlockSize=4096;
    internal const ulong VolumeId=1026,RootOid=1027,FirstNode=1030,FirstFileId=16;
    internal int MiB {get;}
    internal int Blocks=>MiB*256;
    internal int DescriptorStart=>1;
    internal int DescriptorCount=>8;
    internal int DescriptorGroups=>DescriptorCount/2;
    internal int DataStart=>DescriptorStart+DescriptorCount;
    internal int DataCount {get;}
    internal int DataGroups=>DataCount/4;
    internal int PoolMap=>DataStart+DataCount;
    internal int SlotCount=>16;
    internal int Pool=>PoolMap+SlotCount;
    internal int PoolCount=>6;
    internal int Retained=>PoolCount/2;
    internal int PoolQueueLimit=>1;
    internal int MainQueueLimit {get;}
    internal int MinEphemeral=>Math.Min(8,MainQueueLimit);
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

    internal static SingleChunkLayout For(int mib)=>mib switch
    {
        4 or 16=>new(mib,52,1),
        64=>new(mib,160,4),
        128=>new(mib,304,8),
        _=>throw new InvalidDataException("Not a supported single-chunk APFS profile.")
    };

    SingleChunkLayout(int mib,int dataCount,int queueLimit)
    {
        MiB=mib;
        DataCount=dataCount;
        MainQueueLimit=queueLimit;
        Need(Blocks<=BlockSize*8 && First<Limit && DescriptorCount%2==0 && DataCount%4==0 &&
            DescriptorGroups>Retained && DataGroups>Retained && SlotCount>Retained,"ring capacity");
    }

    // Reduce before multiplying so the address arithmetic stays bounded.
    static int Ring(long xid,int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(xid);
        return (int)((xid-1)%count);
    }

    internal int Map(long xid)=>DescriptorStart+2*Ring(xid,DescriptorGroups);
    internal int Data(long xid)=>DataStart+4*Ring(xid,DataGroups);
    internal int Slot(long xid)=>PoolMap+Ring(xid,SlotCount);
    internal int Cib(long xid)=>Pool+2*Ring(xid,Retained);
    internal int DescriptorNext(long xid)=>(Map(xid)-DescriptorStart+2)%DescriptorCount;
    internal int DataNext(long xid)=>(Data(xid)-DataStart+4)%DataCount;

    // A range test only. The caller must still exclude all reachable and
    // deferred extents and respect the separate internal-pool domain.
    internal bool InMainArea(int start,int count)=>start>=First && count>0 && count<=Limit-start;

    static void Need(bool value,string what)
    {
        if(!value)throw new InvalidDataException("APFS single-chunk layout: "+what);
    }

    static ReadOnlySpan<byte> Page(ReadOnlySpan<byte> p,int block)=>p.Slice(block*BlockSize,BlockSize);
    static int Short(ReadOnlySpan<byte> p,int offset)=>ReadUInt16LittleEndian(p[offset..]);
    static uint Word(ReadOnlySpan<byte> p,int offset)=>ReadUInt32LittleEndian(p[offset..]);
    static ulong Long(ReadOnlySpan<byte> p,int offset)=>ReadUInt64LittleEndian(p[offset..]);

    static void Object(ReadOnlySpan<byte> p,ulong id,uint type,uint subtype=0)=>
        Need(Bytes.Valid(p) && Long(p,8)==id && Long(p,16)==1 && Word(p,24)==type && Word(p,28)==subtype,
            "object identity, type or checksum");

    internal void ValidateBlank(FreshImage image)
    {
        Need(image.Length==(long)Blocks*BlockSize && image.UsedBytes==First*BlockSize &&
            image.MetadataPages==18,"empty image geometry");
        var prefix=new byte[First*BlockSize];
        for(int block=0;block<First;block++)
            image.Read((long)block*BlockSize,prefix.AsSpan(block*BlockSize,BlockSize));
        ValidatePrefix(prefix,image.Length);
        var volume=Page(prefix,Volume);
        Need(new Guid(Page(prefix,0)[72..88],true)==image.ContainerId &&
            new Guid(volume[240..256],true)==image.VolumeUuid && Long(volume,304)==image.Created,"planner identity");
    }

    // Validate every byte up to First; this neither reads the free suffix
    // nor binds the caller's expected UUIDs. The origin and full-image SHA
    // checks remain necessary before preparing any transaction.
    internal void ValidatePrefix(ReadOnlySpan<byte> prefix,long imageBytes)
    {
        Need(imageBytes==(long)Blocks*BlockSize && prefix.Length==First*BlockSize,"image or prefix length");
        var nx=Page(prefix,0);
        Object(nx,1,0x80000001);
        Need(nx.SequenceEqual(Page(prefix,Map(1)+1)) && nx[32..36].SequenceEqual("NXSB"u8) &&
            Word(nx,36)==BlockSize && Long(nx,40)==(ulong)Blocks && Long(nx,88)==FirstNode && Long(nx,96)==2 &&
            Word(nx,104)==DescriptorCount && Word(nx,108)==DataCount && Long(nx,112)==(ulong)DescriptorStart &&
            Long(nx,120)==(ulong)DataStart && Word(nx,128)==DescriptorNext(1) && Word(nx,132)==DataNext(1) &&
            Word(nx,136)==0 && Word(nx,140)==2 && Word(nx,144)==0 && Word(nx,148)==4 &&
            Long(nx,152)==1024 && Long(nx,160)==(ulong)ContainerMap && Long(nx,168)==1025 &&
            Word(nx,180)==1 && Long(nx,184)==VolumeId &&
            Long(nx,1312)==((ulong)MinEphemeral<<32|4UL<<16|1),"NX geometry and high water");

        EmptyPages(prefix,DescriptorStart+2,DataStart);
        EmptyPages(prefix,DataStart+4,PoolMap);
        EmptyPages(prefix,PoolMap+1,Pool);
        EmptyPages(prefix,Pool+2,Catalog);
        Checkpoint(prefix);
        Space(prefix);
        Trees(prefix);
        Canonical(prefix);
    }

    static void EmptyPages(ReadOnlySpan<byte> prefix,int start,int end)=>
        Need(!prefix[(start*BlockSize)..(end*BlockSize)].ContainsAnyExcept((byte)0),"occupied spare page");

    void Checkpoint(ReadOnlySpan<byte> prefix)
    {
        var map=Page(prefix,Map(1));
        Object(map,1,0x4000000c);
        Need(Word(map,32)==1 && Word(map,36)==4,"ephemeral mapping count");
        ReadOnlySpan<ulong> ids=[1025,1024,1028,1029];
        ReadOnlySpan<uint> types=[0x80000011,0x80000005,0x80000002,0x80000002];
        for(int i=0;i<4;i++)
        {
            int at=40+i*40;
            uint subtype=i>=2?9u:0;
            Need(Word(map,at)==types[i] && Word(map,at+4)==subtype && Word(map,at+8)==BlockSize &&
                Word(map,at+12)==0 && Long(map,at+16)==0 && Long(map,at+24)==ids[i] &&
                Long(map,at+32)==(ulong)(DataStart+i),"ephemeral target");
            Object(Page(prefix,DataStart+i),ids[i],types[i],subtype);
        }
        var reaper=Page(prefix,DataStart);
        Need(Long(reaper,32)==1 && Word(reaper,64)==1 && Word(reaper,108)==BlockSize-112,"empty reaper");
    }

    void Space(ReadOnlySpan<byte> prefix)
    {
        var sm=Page(prefix,DataStart+1);
        Need(Word(sm,32)==BlockSize && Word(sm,36)==BlockSize*8 && Word(sm,40)==126 && Word(sm,44)==507 &&
            Long(sm,48)==(ulong)Blocks && Long(sm,56)==1 && Word(sm,64)==1 && Word(sm,68)==0 &&
            Long(sm,72)==(ulong)InitialFree && Word(sm,80)==384 && Word(sm,128)==392 &&
            Word(sm,148)==SlotCount && Long(sm,152)==(ulong)PoolCount && Word(sm,160)==1 &&
            Word(sm,164)==SlotCount && Long(sm,168)==(ulong)PoolMap && Long(sm,176)==(ulong)Pool &&
            Long(sm,384)==(ulong)Pool,"single chunk and pool");
        Need(Short(sm,320)==1 && Short(sm,322)==SlotCount-1 && Word(sm,324)==336 && Word(sm,328)==344 &&
            Word(sm,332)==352 && Long(sm,336)==1 && Short(sm,344)==0,"active pool slot");
        for(int i=0;i<SlotCount;i++)
            Need(Short(sm,352+i*2)==(i==0 || i==SlotCount-1?ushort.MaxValue:i+1),"pool free list");
        Queue(sm[200..240],Page(prefix,DataStart+2),1028,PoolQueueLimit);
        Queue(sm[240..280],Page(prefix,DataStart+3),1029,MainQueueLimit);

        var cib=Page(prefix,Pool);
        Object(cib,(ulong)Pool,0x40000007);
        Need(Word(cib,32)==0 && Word(cib,36)==1 && Long(cib,40)==1 && Long(cib,48)==0 &&
            Word(cib,56)==Blocks && Word(cib,60)==InitialFree && Long(cib,64)==(ulong)(Pool+1),"CIB and bitmap");
        Bitmap(Page(prefix,PoolMap),2);
        Bitmap(Page(prefix,Pool+1),First);
    }

    static void Bitmap(ReadOnlySpan<byte> bits,int used)
    {
        int full=used/8;
        Need(!bits[..full].ContainsAnyExcept((byte)255) && bits[full]==(1<<(used%8))-1 &&
            !bits[(full+1)..].ContainsAnyExcept((byte)0),"allocated prefix or bitmap padding");
    }

    static void Queue(ReadOnlySpan<byte> desc,ReadOnlySpan<byte> root,ulong oid,int limit)
    {
        Need(Long(desc,0)==0 && Long(desc,8)==oid && Long(desc,16)==0 && Short(desc,24)==limit &&
            Short(root,32)==7 && Short(root,34)==0 && Word(root,36)==0 && Short(root,42)==576 &&
            Short(root,44)==0 && Short(root,46)==3424 && Word(root,4056)==12 && Word(root,4060)==BlockSize &&
            Word(root,4064)==16 && Word(root,4068)==8 && Long(root,4080)==0 && Long(root,4088)==1,
            "free queue descriptor or empty root");
    }

    void Trees(ReadOnlySpan<byte> prefix)
    {
        var volume=Page(prefix,Volume);
        Object(volume,VolumeId,13);
        Need(volume[32..36].SequenceEqual("APSB"u8) && Long(volume,88)==5 && Long(volume,128)==(ulong)VolumeMap &&
            Long(volume,136)==RootOid && Long(volume,144)==(ulong)ExtentRefs && Long(volume,152)==(ulong)Snapshot &&
            Long(volume,176)==FirstFileId && Long(volume,184)==0 && Long(volume,192)==0 && Long(volume,216)==0 &&
            Long(volume,224)==5 && Long(volume,232)==0 && Long(volume,256)==Long(volume,304) &&
            Long(volume,64)==Long(volume,304) && Long(volume,312)==1,"blank volume and inode high water");
        Object(Page(prefix,Catalog),RootOid,2,14);
        Object(Page(prefix,ExtentRefs),(ulong)ExtentRefs,0x40000002,15);
        Object(Page(prefix,Snapshot),(ulong)Snapshot,0x40000002,16);
        Need(Word(Page(prefix,Catalog),36)==4 && Word(Page(prefix,ExtentRefs),36)==0 &&
            Word(Page(prefix,Snapshot),36)==0,"empty catalog, refs and snapshot roots");
        Omap(prefix,VolumeMap,VolumeMapRoot,RootOid,Catalog,false);
        Omap(prefix,ContainerMap,ContainerMapRoot,VolumeId,Volume,true);
    }

    static void Omap(ReadOnlySpan<byte> prefix,int address,int root,ulong id,int target,bool manual)
    {
        var map=Page(prefix,address);
        Object(map,(ulong)address,0x4000000b);
        Need(Long(map,48)==(ulong)root && Word(map,32)==(manual?1:0) && Word(map,40)==0x40000002,
            "OMAP root pointer");
        var page=Page(prefix,root);
        Object(page,(ulong)root,0x40000002,11);
        const int key=56+448,value=BlockSize-40-16;
        Need(Word(page,32)==7 && Word(page,36)==1 && Short(page,40)==0 && Short(page,42)==448 &&
            Short(page,56)==0 && Short(page,58)==16 && Long(page,key)==id && Long(page,key+8)==1 &&
            Word(page,value)==0 && Word(page,value+4)==BlockSize && Long(page,value+8)==(ulong)target,
            "OMAP leaf target");
    }

    // Catch noncanonical padding, hidden records or unsupported fields
    // outside the independently checked pointers, bitmaps and counts.
    void Canonical(ReadOnlySpan<byte> prefix)
    {
        var vol=Page(prefix,Volume);
        var bytes=vol[704..960];
        int end=bytes.IndexOf((byte)0);
        Need(end>0,"unterminated or empty label");
        string label;
        try{label=new UTF8Encoding(false,true).GetString(bytes[..end]);}
        catch(DecoderFallbackException ex){throw new InvalidDataException("Invalid APFS label encoding.",ex);}
        using var fresh=new FreshImage(MiB,new Guid(Page(prefix,0)[72..88],true),
            new Guid(vol[240..256],true),label,Long(vol,304),[],
            static (_,_,_)=>throw new InvalidDataException("Unexpected payload in blank image."));
        Need(fresh.UsedBytes==First*BlockSize && fresh.MetadataPages==18,"unexpected canonical geometry");
        Span<byte> page=stackalloc byte[BlockSize];
        for(int n=0;n<First;n++)
        {
            fresh.Read((long)n*BlockSize,page);
            if(!page.SequenceEqual(Page(prefix,n)))
                throw new InvalidDataException($"APFS single-chunk layout: noncanonical blank page {n}.");
        }
    }
}

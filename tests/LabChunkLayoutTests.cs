using Apfs.Reader.Transactions;
using Apfs.Mount;
using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkLayoutTests(string root)
    {
        int before=count;
        foreach(int mib in new[]{int.MinValue,-1,0,4,16,64,128,193,256,65535,65537,int.MaxValue})
            Reject<InvalidDataException>(()=>ChunkLayout.For(mib),"unsupported multi-chunk capacity");
        ChunkCases.Check(192,8,316,2,1,341,358,48661,8050,1,11,1);
        ChunkCases.Check(512,12,388,4,1,417,440,129762,21553,1,29,1);
        ChunkCases.Check(1024,20,992,8,1,1029,1064,259523,43076,1,116,2);
        ChunkCases.Check(4096,35,4112,32,1,4164,4271,1038091,172303,1,512,8);
        ChunkCases.Check(16384,98,10256,128,2,10371,10769,4152361,690265,1,512,32);
        ChunkCases.Check(65536,280,27672,512,5,27969,29528,16609444,2763319,3,512,100);
        Console.WriteLine($"PASS  {count-before} multi-chunk geometry checks");
    }

    static class ChunkCases
    {
        const int B=4096;
        static int NoData(ulong id,long at,Span<byte> dest)=>throw new Exception("unexpected body read");
        static uint Word(byte[] page,int at)=>ReadUInt32LittleEndian(page.AsSpan(at));
        static ulong Long(byte[] page,int at)=>ReadUInt64LittleEndian(page.AsSpan(at));

        internal static void Check(int mib,int descriptors,int data,int chunks,int cibs,int pool,int first,
            int limit,int width,int ipLimit,int mainLimit,int volumes)
        {
            var g=ChunkLayout.For(mib);
            using var image=Fresh(mib,[],NoData);
            g.ValidateBlank(image);
            using var renamed=new FreshImage(mib,Guid.NewGuid(),Guid.NewGuid(),"多块组 📷",FreshTime+13,[],NoData);
            g.ValidateBlank(renamed);
            var tree=InspectFresh(image);
            Require(g.MiB==mib && g.Length==(long)mib<<20 && g.Blocks==mib*256 &&
                image.Length==g.Length && image.UsedBytes==(long)first*B && image.MetadataPages==17+cibs &&
                g.Chunks==chunks && g.Cibs==cibs && g.DescriptorCount==descriptors && g.DataCount==data &&
                g.DataStart==1+descriptors && g.PoolMap==pool-16 && g.Pool==pool && g.PoolWidth==chunks+cibs &&
                g.PoolCount==first-8-pool && g.InitialFree==mib*256-first && g.First==first &&
                g.Limit==limit && g.VolumeWidth==width && g.MaxVolumes==volumes &&
                g.PoolQueueLimit==ipLimit && g.MainQueueLimit==mainLimit,"independent profile "+mib);
            Require(tree.Root.Children.Count==0 && tree.Volume.Block==first-3 &&
                tree.Volume.ExtentTree==first-7 && tree.Volume.SnapshotTree==first-6 &&
                tree.Volume.ObjectMap==first-4 && tree.Volume.AllocatedBlocks==5,"empty raw addresses");
            Require(g.Offset(g.Blocks-1)==image.Length-B && g.InMainArea(first,limit-first) &&
                !g.InMainArea(first-1,1) && !g.InMainArea(limit,1) && !g.InMainArea(first,limit-first+1) &&
                !g.InMainArea(int.MaxValue,1) && !g.InMainArea(first,0),"long offsets and main bounds");
            for(int i=0;i<chunks;i++)
                Require(g.ChunkStart(i)==i*32768 && g.ChunkBlocks(i)==(mib==192 && i==1?16384:32768),
                    "chunk length, including partial last chunk");
            for(int i=0;i<cibs;i++)
                Require(g.CibEntries(i)==Math.Min(126,chunks-126*i),"CIB tail");
            foreach(Action invalid in new Action[]{
                ()=>g.Offset(-1),()=>g.Offset(g.Blocks),()=>g.ChunkStart(-1),()=>g.ChunkBlocks(chunks),
                ()=>g.CibEntries(cibs),()=>g.Map(0),()=>g.Nx(long.MinValue),()=>g.Data(-1),()=>g.Slot(0),
                ()=>g.Cib(1,cibs),()=>g.Bitmap(1,-1),()=>g.Bitmap(1,chunks),()=>g.VolumeStart(1)})
                Reject<ArgumentOutOfRangeException>(invalid,"out of profile or ring");

            using var directory=Fresh(mib,[NewItem(16,2,"extra")],NoData);
            Require(directory.UsedBytes==image.UsedBytes,"same high water with a different catalog");
            Reject<InvalidDataException>(()=>g.ValidateBlank(directory),"nonempty catalog");
            Reject<InvalidDataException>(()=>ChunkLayout.For(mib==192?512:192).ValidateBlank(image),"wrong capacity");
            Rings(g);
            BlankPages(g,image);
            DensePrefix(g);
            Console.WriteLine($"CHUNKS  {mib} MiB, {chunks} chunks, {cibs} CIBs, pool {pool}, first {first}");
        }

        static void Rings(ChunkLayout g)
        {
            int map=1,data=g.DataStart,slot=g.PoolMap,segment=g.Pool,main=g.First;
            int Next(int n)=>n==g.DescriptorCount?1:n+1;
            // Advance by physical pages, independently of the modulo helpers.
            for(int xid=1;xid<=g.DataCount/2+2;xid++)
            {
                int nx=Next(map);
                Require(g.Map(xid)==map && g.Nx(xid)==nx && g.DescriptorNext(xid)==Next(nx)-1 &&
                    g.Data(xid)==data && g.Slot(xid)==slot && g.PoolStart(xid)==segment &&
                    g.Cib(xid,g.Cibs-1)==segment+g.Cibs-1 && g.Bitmap(xid,0)==segment+g.Cibs &&
                    g.Bitmap(xid,g.Chunks-1)==segment+g.PoolWidth-1,"ring and packed internal-pool range");
                if(xid>=2)
                {
                    Require(g.VolumeStart(xid)==main && g.InMainArea(main,g.VolumeWidth),"main slot bounds");
                    main+=g.VolumeWidth;
                    if(main+g.VolumeWidth>g.Limit)main=g.First;
                }
                for(int prev=Math.Max(1,xid-2);prev<xid;prev++)
                    Require(map!=g.Map(prev) && nx!=g.Nx(prev) && map!=g.Nx(prev) && nx!=g.Map(prev) &&
                        segment!=g.PoolStart(prev) && data!=g.Data(prev) && slot!=g.Slot(prev),"disjoint retained views");
                map=Next(nx);
                data+=4;
                if(data==g.PoolMap)data=g.DataStart;
                Require(g.DataNext(xid)==data-g.DataStart,"data cursor wrap");
                if(++slot==g.Pool)slot=g.PoolMap;
                segment+=g.PoolWidth;
                if(segment==g.Catalog)segment=g.Pool;
            }
            if(g.MiB==4096)
                Require(g.Map(18)==35 && g.Nx(18)==1 && g.DescriptorNext(18)==1 &&
                    g.Map(19)==2 && g.Map(36)==1,"odd descriptor wrap");
            const long high=long.MaxValue;
            Require(g.Map(high)==g.Map(high-g.DescriptorCount) && g.Nx(high)==g.Nx(high-g.DescriptorCount) &&
                g.Data(high)==g.Data(high-g.DataCount/4) && g.Slot(high)==g.Slot(high-16) &&
                g.PoolStart(high)==g.PoolStart(high-3) && g.VolumeStart(high)==g.VolumeStart(high-6),
                "bounded arithmetic at maximum XID");
        }

        static void BlankPages(ChunkLayout g,FreshImage image)
        {
            var page=new byte[B];
            int[] active=g.InitialPages().ToArray();
            Require(active.Length==image.MetadataPages && active.Distinct().Count()==active.Length,"all active pages");
            foreach(int block in active)
            {
                image.Read((long)block*B,page);
                g.ValidateInitialPage(block,page);
                page[^1]^=1;
                Reject<InvalidDataException>(()=>g.ValidateInitialPage(block,page),"mutated active page");
            }
            foreach(int block in new[]{3,g.DataStart-1,g.DataStart+4,g.PoolMap-1,g.PoolMap+1,g.Pool-1,
                g.Pool+g.Cibs+1,g.PoolStart(2),g.PoolStart(3),g.Catalog-1,g.First,g.Limit-1,g.Limit,g.Blocks-1})
            {
                page.AsSpan().Fill(0xa5);
                image.Read((long)block*B,page);
                Require(!page.AsSpan().ContainsAnyExcept((byte)0),"zero spare or tail page");
                Reject<InvalidDataException>(()=>g.ValidateInitialPage(block,page),"not an active block");
            }
            Reject<InvalidDataException>(()=>g.ValidateInitialPage(0,page.AsSpan(1)),"short page");
            void Resealed(int block,params int[] offsets)
            {
                foreach(int at in offsets)
                {
                    image.Read((long)block*B,page);
                    page[at]^=1;
                    FixtureChecksum(page);
                    Require(Apfs.Core.Bytes.Valid(page),"corruption has a valid checksum");
                    Reject<InvalidDataException>(()=>g.ValidateInitialPage(block,page),$"resealed block {block}, byte {at}");
                }
            }
            Resealed(0,40,88,96,104,108,112,120,128,132,136,140,144,148,160,180,1316);
            Resealed(1,36,40,64,72,112,152,192);
            Resealed(g.DataStart,32,64,108);
            foreach(int queue in new[]{g.DataStart+2,g.DataStart+3})
                Resealed(queue,8,28,32,34,36,42,44,46,4056,4060,4064,4068,4080,4088);
            Resealed(g.DataStart+1,36,40,48,56,64,68,72,80,128,152,164,168,176,224,264,320,322,344,382,384);
            for(int i=0;i<g.Cibs;i++)
            {
                Resealed(g.DataStart+1,384+8*i);
                int last=40+(g.CibEntries(i)-1)*32;
                Resealed(g.Pool+i,8,32,36,40,48,56,60,64,last,last+8,last+16,last+20,last+24,last+32);
            }
            Resealed(g.Volume,88,128,136,144,152,176,184,192,224,232);
            Resealed(g.ContainerMapRoot,504,512,4048);
            Resealed(g.VolumeMapRoot,504,512,4048);
        }

        static void Prefix(byte[] page,int bits)
        {
            int different=0;
            for(int i=0;i<B;i++)
                different|=page[i]^((1<<Math.Clamp(bits-i*8,0,8))-1);
            Require(different==0,"exact bitmap prefix including padding");
        }

        // Fill the existing XID 1 planner to its reserve using a logical
        // file. Its data are never materialized. The catalog moves to the
        // end and the pool now needs bitmaps for all occupied chunks.
        static void DensePrefix(ChunkLayout g)
        {
            long length=(long)(g.Limit-g.First)*B-11;
            long received=0;
            static byte Pattern(long at)=>(byte)((at*29+7)%251);
            int Read(ulong id,long at,Span<byte> dest)
            {
                received+=dest.Length;
                if(received>65536 || id!=16 || at<0 || at>length-dest.Length)
                    throw new Exception("unexpected data read or excessive buffering");
                for(int i=0;i<dest.Length;i++)dest[i]=Pattern(at+i);
                return dest.Length;
            }
            using var image=Fresh(g.MiB,[NewItem(16,2,"range.bin",length)],Read);
            Reject<InvalidDataException>(()=>g.ValidateBlank(image),"nonempty logical image");
            var tree=InspectFresh(image);
            var file=tree.Root.Children.Single();
            Require(received==0 && file.Length==length && file.Readable && image.UsedBytes==(long)g.Limit*B &&
                tree.Volume.Block==g.Limit-3 && tree.Volume.ExtentTree==g.Limit-7 &&
                tree.Volume.SnapshotTree==g.Limit-6 && tree.Volume.ObjectMap==g.Limit-4,
                "relocated metadata without body reads");
            var cib=new byte[B];
            var bits=new byte[B];
            int ordinal=0;
            for(int i=0;i<g.Chunks;i++)
            {
                if(i%126==0)image.Read((long)(g.Pool+i/126)*B,cib);
                int at=40+i%126*32;
                int start=i*32768,count=Math.Min(32768,g.Blocks-start),used=Math.Clamp(g.Limit-start,0,count);
                Require(Long(cib,at)==1 && Long(cib,at+8)==(ulong)start &&
                    Word(cib,at+16)==count && Word(cib,at+20)==count-used,"dense chunk accounting");
                ulong map=Long(cib,at+24);
                if(used==0)Require(map==0,"no bitmap for empty chunk");
                else
                {
                    Require(map==(ulong)g.Bitmap(1,ordinal++),"ordered, packed main bitmaps");
                    image.Read(checked((long)map*B),bits);
                    Prefix(bits,used);
                }
            }
            image.Read((long)g.PoolMap*B,bits);
            Prefix(bits,g.Cibs+ordinal);
            Require(image.MetadataPages==16+g.Cibs+ordinal,"all occupied chunk maps");
            var probe=new byte[97];
            foreach(long at in new[]{0,length-probe.Length,(1L<<31)-41,(1L<<32)-41,
                (32768L-g.Catalog)*B-41,(126L*32768-g.Catalog)*B-41,(504L*32768-g.Catalog)*B-41})
            {
                if(at<0 || at>length-probe.Length)continue;
                tree.Read(file,at,probe);
                for(int i=0;i<probe.Length;i++)Require(probe[i]==Pattern(at+i),"64-bit cross-boundary file read");
            }
            image.Read((long)g.Catalog*B+length,probe.AsSpan(0,11));
            Require(!probe.AsSpan(0,11).ContainsAnyExcept((byte)0),"file tail slack");
            Console.WriteLine($"PROBE  {g.MiB} MiB, {ordinal} bitmaps, {received} of {length} payload bytes");
        }
    }
}

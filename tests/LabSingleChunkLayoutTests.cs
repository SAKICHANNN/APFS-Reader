using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabSingleChunkLayoutTests(string root)
    {
        int before=count;
        foreach(int mib in new[]{int.MinValue,0,1,8,32,96,129,192,512,1024,65536,int.MaxValue})
            Reject<InvalidDataException>(()=>LabSingleChunkLayout.For(mib),"unsupported or multi-chunk geometry");
        // Observed FreshImage profiles, expressed independently of the
        // address calculations in LabSingleChunkLayout.
        BlankProfile(4,52,61,77,83,91,1008,1);
        BlankProfile(16,52,61,77,83,91,4056,1);
        BlankProfile(64,160,169,185,191,199,16221,4);
        BlankProfile(128,304,313,329,335,343,32441,8);
        Console.WriteLine($"PASS  {count-before} single-chunk layout checks");
    }

    static void BlankProfile(int mib,int dataCount,int poolMap,int pool,int catalog,int first,int limit,int mainLimit)
    {
        const int b=4096;
        static int NoData(ulong id,long at,Span<byte> target)=>throw new Exception("unexpected body read");
        var g=LabSingleChunkLayout.For(mib);
        using var image=Fresh(mib,[],NoData);
        g.ValidateBlank(image);
        var tree=InspectFresh(image);
        Require(tree.Root.Children.Count==0 && tree.Volume.Block==catalog+5 && tree.Volume.ExtentTree==catalog+1 &&
            tree.Volume.SnapshotTree==catalog+2 && tree.Volume.ObjectMap==catalog+4 &&
            tree.Volume.RootId==1027 && tree.Volume.AllocatedBlocks==5,"independent core view");
        Require(g.MiB==mib && g.Blocks==mib*256 && g.Blocks<=b*8 && image.Length==g.Blocks*b &&
            image.MetadataPages==18 && image.UsedBytes==first*b && g.DescriptorStart==1 &&
            g.DescriptorCount==8 && g.DataStart==9 && g.DataCount==dataCount && g.PoolMap==poolMap &&
            g.SlotCount==16 && g.Pool==pool && g.PoolCount==6 && g.Retained==3 && g.Catalog==catalog &&
            g.ExtentRefs==catalog+1 && g.Snapshot==catalog+2 && g.VolumeMapRoot==catalog+3 &&
            g.VolumeMap==catalog+4 && g.Volume==catalog+5 && g.ContainerMapRoot==catalog+6 &&
            g.ContainerMap==catalog+7 && g.First==first && g.Limit==limit &&
            g.InitialFree==g.Blocks-first && g.PoolQueueLimit==1 &&
            g.MainQueueLimit==mainLimit && g.MinEphemeral==mainLimit,"profile boundaries "+mib);

        // The two bitmap domains have different origins. In particular the
        // active CIB and its bitmap occupy only the first two internal bits.
        var prefix=new byte[first*b];
        var active=new HashSet<int>{0,1,2,9,10,11,12,poolMap,pool,pool+1};
        active.UnionWith(Enumerable.Range(catalog,8));
        for(int n=0;n<first;n++)
        {
            var p=prefix.AsSpan(n*b,b);
            p.Fill(0xa5);
            image.Read((long)n*b,p);
            Require(p.ContainsAnyExcept((byte)0)==active.Contains(n),"active or reserved blank page "+n);
        }
        Require(prefix[poolMap*b]==3 && !prefix.AsSpan(poolMap*b+1,b-1).ContainsAnyExcept((byte)0),
            "internal bitmap at relative origin");
        for(int i=0;i<b;i++)
        {
            int expected=(1<<Math.Clamp(first-i*8,0,8))-1;
            Require(prefix[(pool+1)*b+i]==expected,"exact main allocation including padding");
        }
        var suffix=new byte[b];
        foreach(int n in new[]{first,limit-1,limit,g.Blocks-1})
        {
            suffix.AsSpan().Fill(0xa5);
            image.Read((long)n*b,suffix);
            Require(!suffix.AsSpan().ContainsAnyExcept((byte)0),"first free and tail reserve");
        }
        Require(g.InMainArea(first,limit-first) && g.InMainArea(limit-1,1) && !g.InMainArea(first-1,1) &&
            !g.InMainArea(first,limit-first+1) && !g.InMainArea(limit,1) && !g.InMainArea(first,0) &&
            !g.InMainArea(first,-1) && !g.InMainArea(int.MaxValue,int.MaxValue) && !g.InMainArea(int.MinValue,1),
            "bounded run independent of availability");

        // Walk by incrementing the prior slot and wrapping at the measured
        // edge. No dependence on the writer's modulo helpers.
        int map=1,data=9,slot=poolMap,cib=pool;
        for(int xid=1;xid<=384;xid++)
        {
            Require(g.Map(xid)==map && g.Data(xid)==data && g.Slot(xid)==slot && g.Cib(xid)==cib,
                "ring addresses");
            if(xid>=3)for(int old=xid-2;old<xid;old++)
                Require(g.Map(old)!=map && g.Data(old)!=data && g.Slot(old)!=slot && g.Cib(old)!=cib,
                    "disjoint retained views");
            map=map+2==9?1:map+2;
            data=data+4==poolMap?9:data+4;
            slot=slot+1==pool?poolMap:slot+1;
            cib=cib+2==catalog?pool:cib+2;
            Require(g.DescriptorNext(xid)==map-1 && g.DataNext(xid)==data-9,"relative NX cursors");
        }
        Require(g.Map(long.MaxValue)==g.Map(long.MaxValue-4) &&
            g.Data(long.MaxValue)==g.Data(long.MaxValue-dataCount/4) &&
            g.Slot(long.MaxValue)==g.Slot(long.MaxValue-16) && g.Cib(long.MaxValue)==g.Cib(long.MaxValue-3),
            "reduce before multiplying");
        Reject<ArgumentOutOfRangeException>(()=>g.Map(0),"zero xid");
        Reject<ArgumentOutOfRangeException>(()=>g.Data(long.MinValue),"negative xid");

        using var changed=new FreshImage(mib,Guid.NewGuid(),Guid.NewGuid(),"实验 · 目录 📷",FreshTime+59,[],NoData);
        g.ValidateBlank(changed);
        using var directory=Fresh(mib,[NewItem(16,2,"not-empty")],NoData);
        Require(directory.UsedBytes==image.UsedBytes,"nonempty tree with the same first free block");
        Reject<InvalidDataException>(()=>g.ValidateBlank(directory),"unplanned directory");
        using var payload=Fresh(mib,[NewItem(16,2,"data",1)],NoData);
        Reject<InvalidDataException>(()=>g.ValidateBlank(payload),"payload not read or adopted");
        Reject<InvalidDataException>(()=>g.ValidatePrefix(prefix.AsSpan(1),image.Length),"short prefix");
        Reject<InvalidDataException>(()=>g.ValidatePrefix(prefix,image.Length-1),"partial volume");
        Reject<InvalidDataException>(()=>LabSingleChunkLayout.For(mib==4?16:4).ValidateBlank(image),"other capacity");

        // Every prefix page is covered, including all unallocated ring and
        // pool slots. A mutation stays in this scratch byte array only.
        for(int n=0;n<first;n++)
        {
            int at=(n+1)*b-1;
            prefix[at]^=1;
            Reject<InvalidDataException>(()=>g.ValidatePrefix(prefix,image.Length),"mutated page "+n);
            prefix[at]^=1;
        }

        void Bad(int n,params int[] fields)
        {
            var page=prefix.AsSpan(n*b,b);
            var original=page.ToArray();
            foreach(int field in fields)
            {
                page[field]^=0xff;
                FixtureChecksum(page);
                if(n==0)page.CopyTo(prefix.AsSpan(2*b,b)); // coherent primary and descriptor
                Reject<InvalidDataException>(()=>g.ValidatePrefix(prefix,image.Length),$"resealed {n}:{field}");
                original.CopyTo(page);
                if(n==0)page.CopyTo(prefix.AsSpan(2*b,b));
            }
        }
        Bad(0,40,88,96,104,108,112,120,128,132,136,140,144,148,152,160,168,180,184,1312,1316);
        Bad(1,36,40,64,72,112,152,192);
        Bad(9,32,64,108);
        Bad(10,36,40,48,56,64,72,80,128,148,152,160,164,168,176,200,208,216,224,240,248,256,
            264,320,322,324,328,332,336,344,352,354,382,384);
        foreach(int q in new[]{11,12})Bad(q,8,28,32,36,42,46,60,4056,4064,4080,4088);
        Bad(pool,8,32,36,40,48,56,60,64);
        Bad(catalog,8,36,4056,4080);
        Bad(catalog+1,28,36);
        Bad(catalog+2,28,36);
        foreach(int p in new[]{catalog+3,catalog+6})Bad(p,8,36,42,56,504,512,4048);
        foreach(int p in new[]{catalog+4,catalog+7})Bad(p,32,40,48);
        Bad(catalog+5,64,88,128,136,144,152,176,184,192,216,224,232,256,304,312,704,959);
        g.ValidatePrefix(prefix,image.Length);
        Console.WriteLine($"CHUNK  {mib} MiB, data {dataCount}, pool {pool}, catalog {catalog}, first {first}");
    }
}

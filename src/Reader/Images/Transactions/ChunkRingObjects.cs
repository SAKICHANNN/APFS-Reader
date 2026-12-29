using Apfs.Core;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal static partial class ChunkRing
{
    readonly record struct Objects(Guid Volume,ulong BaseOid,ulong Seals);

    // The formatter writes each physical OMAP tree contiguously before its
    // header. Decode all reachable pages, including non-leaf separators.
    // Bound reads before following any address, even for resealed headers.
    static ImageTreeRecord[] ObjectMap(Func<int,byte[]> read,int header,int expectedRoot,ulong xid,bool container)
    {
        var p=Read(read,header);
        Object(p,(ulong)header,xid,0x4000000b,0);
        Need(U32(p,32)==(container?1:0) && U32(p,36)==0 && U32(p,40)==0x40000002 &&
            U32(p,44)==0x40000002,"OMAP header");
        int root=Address(p,48,expectedRoot,header);
        Need(root==expectedRoot,"gap before OMAP");
        // For the 1536-node profile the catalog itself needs <=1552
        // pages and an OMAP leaf fits >=100 mappings. Leave bounded slack.
        Need(header-root<=(container?1:64),"unexpected OMAP page count");
        var pages=new Dictionary<ulong,byte[]>();
        for(int block=root;block<header;block++)
        {
            var node=Read(read,block);
            Need(U64(node,16)==xid,"stale OMAP page");
            pages.Add((ulong)block,node);
        }
        var tree=ImageTree.Decode(ImageTreeKind.ObjectMap,(ulong)root,xid,pages);
        Need(tree.PageCount==pages.Count,"noncompact OMAP");
        var rows=tree.Records;
        foreach(var row in rows)
            Need(U64(row.Key,8)==xid && U32(row.Value,0)==0 && U32(row.Value,4)==B,"stale or indirect mapping");
        return rows;
    }

    static Objects Inspect(ChunkLayout g,Func<int,byte[]> read,ChunkFrame f,ulong nextOid)
    {
        ulong xid=(ulong)f.Xid;
        int header=f.End-3,volumeMap=header-1;
        var container=ObjectMap(read,f.End-1,f.End-2,xid,true);
        Need(container.Length==1 && U64(container[0].Key,0)==1026 &&
            U64(container[0].Value,8)==(ulong)header,"container OMAP target");
        var volume=Read(read,header);
        Object(volume,1026,xid,13,0);
        var id=new Guid(volume.AsSpan(240,16),true);
        Need(volume.AsSpan(32,4).SequenceEqual("APSB"u8) && id!=Guid.Empty &&
            U64(volume,88)==(xid==1?5UL:(ulong)(header-f.Start+1)) &&
            U64(volume,128)==(ulong)volumeMap && U64(volume,136)==1027 &&
            U64(volume,152)==(ulong)g.Snapshot,"volume identity, ownership or tree pointers");
        if(xid==1)g.ValidateInitialPage(header,volume);
        int refs=Address(volume,144,f.Start+1,volumeMap-1);
        var refRoot=Read(read,refs);
        Object(refRoot,(ulong)refs,xid,0x40000002,15);
        ulong refPages=U64(refRoot,4088);
        int gap=xid==1?1:0; // XID 1 also includes the snapshot root.
        Need(refPages>0 && refPages<(ulong)(volumeMap-refs-gap),"extent tree length");
        int mapRoot=refs+(int)refPages+gap;
        var rows=ObjectMap(read,volumeMap,mapRoot,xid,false);
        Need(rows.Length>0 && nextOid>=1030UL+(ulong)rows.Length-1,"catalog OID underflow");
        ulong firstNew=nextOid-(ulong)(rows.Length-1);
        int catalog=Address(rows[0].Value,8,f.Start,refs);
        Need(refs-catalog==rows.Length,"catalog physical extent");
        for(int i=0;i<rows.Length;i++)
        {
            ulong expected=i==0?1027UL:firstNew+(ulong)(i-1);
            Need(U64(rows[i].Key,0)==expected && U64(rows[i].Value,8)==(ulong)(catalog+i),
                "catalog mapping or virtual OID sequence");
        }
        var root=Read(read,catalog);
        Object(root,1027,xid,2,14);
        Need(U64(root,4088)==(ulong)rows.Length,"catalog root page count");
        if(xid==1)
        {
            Need(catalog==g.Catalog && refs==g.ExtentRefs && mapRoot==g.VolumeMapRoot,"initial tree positions");
            g.ValidateInitialPage(catalog,root);
            g.ValidateInitialPage(refs,refRoot);
        }
        // NX_CNTR_OBJ_CKSUM_SET counts the main metadata suffix, every
        // CIB, the four ephemeral objects, the CPMap and this NX. Exclude
        // raw payloads, bitmap pages, retired zeros and the shared snapshot.
        return new(id,firstNew,(ulong)(f.End-catalog+g.Cibs+6));
    }

    static int Address(byte[] page,int at,int min,int end)
    {
        ulong address=U64(page,at);
        Need(address>=(ulong)min && address<(ulong)end,"physical address outside main objects");
        return (int)address;
    }

    static void Object(byte[] page,ulong id,ulong xid,uint type,uint subtype)=>
        Need(Bytes.Valid(page) && U64(page,8)==id && U64(page,16)==xid &&
            U32(page,24)==type && U32(page,28)==subtype,"main object identity or checksum");
}

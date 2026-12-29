using Apfs.Reader.Images;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Mount;

// Fixed 4 MiB public case_sensitive.img only. A private memory image, never
// an update to a previously published checkpoint. All addresses below are
// authenticated by SourceHash. No file, device or mount operations.
internal sealed partial class LabPublish
{
    const int BlockSize=4096, Blocks=1024, First=205;
    const string SourceHash="8e7ae7cb2b6d27c48f465635d000aa4a5004cbc21cf5777b681f7369c414ccc2";
    const ulong Mask=(1UL<<60)-1;
    readonly byte[] image;
    readonly ImageTree original;
    // Old FSTree (5), extentref (1), volume OMAP (2), volume header
    // and container OMAP (3). No retired block becomes free in XID 5.
    readonly SortedSet<int> retired=[94,192,193,194,195,196,197,198,202,203,204];
    int next=First;
    int dataEnd;
    ulong timestamp=1760639957424170081; // earliest logical transaction time

    internal static ImageTreeRecord[] ReadCatalog(ReadOnlySpan<byte> pinnedSource)
        =>new LabPublish(pinnedSource).original.Records;

    // Input is the resulting catalog, with old unchanged extents. Only this
    // publisher assigns new extents. Bodies are keyed by private inode ID.
    internal static byte[] Rewrite(ReadOnlySpan<byte> pinnedSource,IEnumerable<ImageTreeRecord> records,
        IReadOnlyDictionary<ulong,byte[]> contents,ulong nextObjectId)
        =>new LabPublish(pinnedSource).Publish(records,contents,nextObjectId);

    LabPublish(ReadOnlySpan<byte> pinnedSource)
    {
        Need(pinnedSource.Length==BlockSize*Blocks,"image size");
        image=pinnedSource.ToArray();
        Need(Convert.ToHexStringLower(SHA256.HashData(image))==SourceHash,"unknown source");
        var index=ReadPhysical(ImageTreeKind.ObjectMap,194);
        var nodes=new Dictionary<ulong,byte[]>();
        foreach(var map in index.Records)
        {
            var node=Page(checked((int)Get64(map.Value,8)));
            Need(Get64(node,16)==Get64(map.Key,8),"object-map generation");
            nodes.Add(Get64(map.Key,0),node.ToArray());
        }
        original=ImageTree.Decode(ImageTreeKind.Catalog,1028,4,nodes);
    }

    ImageTree ReadPhysical(ImageTreeKind kind,int n)
        =>ImageTree.Decode(kind,(ulong)n,4,new Dictionary<ulong,byte[]>{{(ulong)n,Page(n).ToArray()}});

    byte[] Publish(IEnumerable<ImageTreeRecord> records,IReadOnlyDictionary<ulong,byte[]> contents,ulong nextObjectId)
    {
        var rows=ImageTree.Plan(ImageTreeKind.Catalog,Bounded(records)).Records;
        var payloads=new SortedDictionary<ulong,byte[]>();
        int available=Blocks-First;
        foreach(var (id,bytes) in contents)
        {
            Need(bytes.Length<=(long)available*BlockSize && payloads.Count<rows.Length,"body budget");
            available-=BlockCount(bytes.Length);
            Need(payloads.TryAdd(id,bytes.ToArray()),"duplicate payload");
        }
        Validate(rows,payloads,nextObjectId);
        var catalog=rows.Where(r=>Type(r)!=8).ToList();
        var references=ReadPhysical(ImageTreeKind.ExtentRef,94).Records.ToDictionary(Id);
        var living=catalog.Where(r=>Type(r)==3).Select(Id).ToHashSet();
        foreach(var extent in original.Records.Where(r=>Type(r)==8))
        {
            ulong id=Id(extent);
            if(!payloads.ContainsKey(id) && !(SimpleFile(id) && !living.Contains(id)))
            {
                catalog.Add(extent);
                continue;
            }
            // Only known single-stream, non-clone data can retire. The two
            // hard links to inode 20 are one inode with one stream reference.
            int block=checked((int)Get64(extent.Value,8));
            var reference=references[(ulong)block];
            Need(SimpleFile(id) && Get64(reference.Value,8)==id &&
                Get64(reference.Value,0)==(1UL<<60)+1 && Get32(reference.Value,16)==1 &&
                Get64(extent.Value,0)==BlockSize && retired.Add(block),"unowned data retirement");
            references.Remove((ulong)block);
        }
        foreach(var (id,body) in payloads)
        {
            if(body.Length==0)continue;
            int blocks=BlockCount(body.Length);
            ulong address=Reserve(blocks);
            var data=image.AsSpan((int)address*BlockSize,blocks*BlockSize);
            data.Clear();
            body.CopyTo(data);
            catalog.Add(new(Words((8UL<<60)|id,0),Words((ulong)data.Length,address,0)));
            var owner=new byte[20];
            Set64(owner,0,(1UL<<60)|(ulong)(uint)blocks);
            Set64(owner,8,id);
            Set32(owner,16,1);
            references.Add(address,new(Words((2UL<<60)|address),owner));
        }
        dataEnd=next;
        var fs=ImageTree.Plan(ImageTreeKind.Catalog,catalog,original.LongestKey,original.LongestValue);
        var extentTree=ImageTree.Plan(ImageTreeKind.ExtentRef,references.Values,8,20);
        var ids=new ulong[fs.PageCount];
        ids[0]=1028;
        // Reuse existing virtual IDs, then consume fresh ones starting at
        // nx_next_oid=1034. Deleted node IDs are never reassigned later.
        for(int i=1;i<ids.Length;i++)ids[i]=(ulong)(1029+i);
        ulong nextOid=Math.Max(1034UL,ids[^1]+1);
        ulong firstPage=Reserve(fs.PageCount);
        WriteTree(fs,ids,firstPage,ImageTreeKind.Catalog);
        ulong refRoot=WritePhysical(extentTree,ImageTreeKind.ExtentRef);
        var index=ids.Select((oid,i)=>Mapping(oid,firstPage+(ulong)i));
        ulong volumeMap=WriteObjectMap(193,index);
        ulong volume=Reserve(1);
        WriteVolume((int)volume,volumeMap,refRoot,nextObjectId,catalog);
        ulong containerMap=WriteObjectMap(203,[Mapping(1026,volume)]);
        WriteSpaceManager();
        PublishRing(containerMap,nextOid);
        CheckAccounting(references.Values,fs.PageCount,extentTree.PageCount,payloads);
        return image;
    }

    static IEnumerable<ImageTreeRecord> Bounded(IEnumerable<ImageTreeRecord> records)
    {
        long available=(Blocks-First)*BlockSize;
        foreach(var record in records)
        {
            available-=8L+record.Key.Length+record.Value.Length;
            Need(available>=0,"catalog exceeds budget");
            yield return record;
        }
    }

    static ImageTreeRecord Mapping(ulong oid,ulong block)
        =>new(Words(oid,5),Words((ulong)BlockSize<<32,block));

    ulong WriteObjectMap(int old,IEnumerable<ImageTreeRecord> rows)
    {
        ulong root=WritePhysical(ImageTree.Plan(ImageTreeKind.ObjectMap,rows,16,16),ImageTreeKind.ObjectMap);
        ulong address=Reserve(1);
        var header=Clone(old,(int)address);
        Set64(header,48,root);
        Seal(header);
        return address;
    }

    ulong WritePhysical(ImageTree plan,ImageTreeKind kind)
    {
        ulong start=Reserve(plan.PageCount);
        var ids=Enumerable.Range((int)start,plan.PageCount).Select(i=>(ulong)i).ToArray();
        WriteTree(plan,ids,start,kind);
        return start;
    }

    void WriteTree(ImageTree plan,ulong[] ids,ulong start,ImageTreeKind kind)
    {
        var encoded=plan.Encode(5,ids);
        var readback=new Dictionary<ulong,byte[]>();
        for(int i=0;i<ids.Length;i++)
        {
            var page=Page((int)start+i);
            encoded[ids[i]].CopyTo(page);
            readback.Add(ids[i],page.ToArray());
        }
        var verified=ImageTree.Decode(kind,ids[0],5,readback).Records;
        var expected=plan.Records;
        Need(verified.Length==expected.Length && verified.Zip(expected).All(pair=>Same(pair.First,pair.Second)),
            "serialized tree failed readback");
    }

    void WriteVolume(int address,ulong volumeMap,ulong refRoot,ulong nextObjectId,List<ImageTreeRecord> rows)
    {
        var vol=Clone(202,address);
        // The volume superblock itself and two container OMAP blocks
        // are container-owned. This call precedes writing the latter.
        ulong allocated=(ulong)(address-First),freed=(ulong)(retired.Count-3);
        Set64(vol,64,timestamp+2);
        Set64(vol,88,98+allocated-freed);
        Set64(vol,128,volumeMap);
        Set64(vol,144,refRoot);
        Set64(vol,176,nextObjectId);
        var inodes=rows.Where(r=>Type(r)==3).ToArray();
        Set64(vol,184,(ulong)inodes.Count(r=>Mode(r)==8));
        Set64(vol,192,(ulong)inodes.Count(r=>Mode(r)==4 && Id(r)>3));
        Set64(vol,224,Get64(vol,224)+allocated);
        Set64(vol,232,Get64(vol,232)+freed);
        Set64(vol,256,timestamp);
        vol.Slice(320,7*48).CopyTo(vol[368..]);
        vol.Slice(320,32).Clear();
        "APFSReader offline publish"u8.CopyTo(vol[320..]);
        Set64(vol,352,timestamp+1);
        Set64(vol,360,5);
        Set64(vol,0x3e0,5);
        Seal(vol);
    }

    ulong Reserve(int count)
    {
        Need(count>0 && count<=Blocks-next,"insufficient free blocks");
        int address=next;
        next+=count;
        return (ulong)address;
    }

    static int BlockCount(int length)=>(length+BlockSize-1)/BlockSize;
    static byte[] Words(params ulong[] words)
    {
        var output=new byte[words.Length*8];
        for(int i=0;i<words.Length;i++)Set64(output,8*i,words[i]);
        return output;
    }
    Span<byte> Page(int n)=>image.AsSpan(n*BlockSize,BlockSize);
    Span<byte> Clone(int source,int target)
    {
        var page=Page(target);
        Page(source).CopyTo(page);
        if((Get32(page,24)&0x40000000)!=0)Set64(page,8,(ulong)target);
        Set64(page,16,5);
        return page;
    }
    static ushort Get16(ReadOnlySpan<byte> b,int p)=>ReadUInt16LittleEndian(b[p..]);
    static uint Get32(ReadOnlySpan<byte> b,int p)=>ReadUInt32LittleEndian(b[p..]);
    static ulong Get64(ReadOnlySpan<byte> b,int p)=>ReadUInt64LittleEndian(b[p..]);
    static void Set16(Span<byte> b,int p,int value)=>WriteUInt16LittleEndian(b[p..],checked((ushort)value));
    static void Set32(Span<byte> b,int p,uint value)=>WriteUInt32LittleEndian(b[p..],value);
    static void Set64(Span<byte> b,int p,ulong value)=>WriteUInt64LittleEndian(b[p..],value);
    static void Need(bool condition,string message)
    {
        if(!condition)throw new InvalidDataException("APFS lab publish: "+message);
    }
}

using Apfs.Reader.Images;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Mount;

// In-memory editor for the case_sensitive.img lab lineage only. The caller
// authenticates the input image, published extent ownership and next APFS ID.
// This layer never reads an image, assigns disk blocks or publishes a checkpoint.
internal sealed partial class LabEdits
{
    const ulong Mask=(1UL<<60)-1, First=66, Block=4096, Capacity=1024*Block;
    const ushort DirectoryMode=0x41ed,FileMode=0x81a4;
    readonly ImageTreeRecord[] frozen;
    Dictionary<ulong,Item> nodes=[];
    internal ulong NextObjectId {get;private set;}

    sealed record Item(ulong Id,byte[] Body,ImageTreeRecord Link,byte[] Stream,
                       ImageTreeRecord[] Extents,byte[]? Pending=null)
    {
        internal ulong Parent=>U64(Body);
        internal bool Folder=>(U16(Body,80)>>12)==4;
        internal uint Count=>U32(Body,56);
        internal byte[] Inode()=>Pack(Body,Link.Key.AsSpan(12),Stream);
    }

    static void Need(bool valid,string reason)
    {
        if(!valid)throw new InvalidDataException("APFS lab catalog: "+reason);
    }
    static ulong U64(byte[] b,int i=0)=>ReadUInt64LittleEndian(b.AsSpan(i));
    static uint U32(byte[] b,int i)=>ReadUInt32LittleEndian(b.AsSpan(i));
    static ushort U16(byte[] b,int i)=>ReadUInt16LittleEndian(b.AsSpan(i));
    static void Put64(byte[] b,int i,ulong value)=>WriteUInt64LittleEndian(b.AsSpan(i),value);
    static void Put32(byte[] b,int i,uint value)=>WriteUInt32LittleEndian(b.AsSpan(i),value);
    static void Put16(byte[] b,int i,int value)=>WriteUInt16LittleEndian(b.AsSpan(i),checked((ushort)value));
    static ulong Id(ImageTreeRecord row)=>U64(row.Key)&Mask;
    static int Kind(ImageTreeRecord row)=>(int)(U64(row.Key)>>60);
    static bool Movable(ulong id)=>id is 18 or >=25 and <=29 or >=First;
    static bool Editable(ulong id)=>Movable(id) || id is 2 or 19 or 20;
    static bool FixedRow(ImageTreeRecord row)=>Kind(row) switch
    {
        3=>!Editable(Id(row)),
        6 or 8=>!Movable(Id(row)) && Id(row)!=20,
        9=>!Movable(U64(row.Value)),
        _=>true
    };

    // Pin all 112 immutable records (including private objects, .fseventsd,
    // resource forks, xattrs, both sibling sets and both names for inode 20).
    // SHA-256 input: catalog order, each pair preceded by two LE u32 lengths.
    static void CheckFixed(ImageTreeRecord[] rows)
    {
        const string pin="3B77FB244304B0556C0A59D0ECB8A4F2DAE2C2011451EF80A64BD0F1F6F773A9";
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var sizes=new byte[8];
        foreach(var r in rows)
        {
            Put32(sizes,0,(uint)r.Key.Length);Put32(sizes,4,(uint)r.Value.Length);
            hash.AppendData(sizes);hash.AppendData(r.Key);hash.AppendData(r.Value);
        }
        Need(rows.Length==112 && Convert.ToHexString(hash.GetHashAndReset())==pin,"unsupported or changed fixed records");
    }

    internal LabEdits(IEnumerable<ImageTreeRecord> seed,ulong nextObjectId=First)
    {
        var rows=ImageTree.Plan(ImageTreeKind.Catalog,seed).Records;
        Need(nextObjectId is >=First and <=Mask && rows.All(r=>Id(r)<nextObjectId),"invalid next object ID");
        Need(rows.Where(r=>Kind(r)==9).All(r=>r.Value.Length>=18),"short drec");
        frozen=rows.Where(FixedRow).ToArray();
        CheckFixed(frozen);
        var mutable=rows.Where(r=>!FixedRow(r)).ToArray();
        var links=rows.Where(r=>Kind(r)==9).ToLookup(r=>U64(r.Value));
        var counts=rows.Where(r=>Kind(r)==9).ToLookup(Id);
        var extents=rows.Where(r=>Kind(r)==8).ToLookup(Id);
        var refs=rows.Where(r=>Kind(r)==6).ToDictionary(Id);
        var claimed=new HashSet<ulong>();
        foreach(var group in extents)
        {
            ulong offset=0;
            foreach(var extent in group)
            {
                var value=extent.Value;
                Need(value.Length==24 && U64(extent.Key,8)==offset && U64(value,16)==0,"extent layout");
                ulong size=U64(value),start=U64(value,8);
                Need(size is >0 and <=Capacity && size%Block==0 && start>0 && start<=1024-size/Block,"extent bounds");
                for(ulong i=0;i<size/Block;i++)Need(claimed.Add(start+i),"shared physical extent");
                offset+=size;
            }
        }
        foreach(var row in mutable.Where(r=>Kind(r)==3))
        {
            ulong id=Id(row);
            var b=row.Value;
            Need(b.Length>=100 && U64(b,8)==id && U64(b,48)==0x8000 && U32(b,60)==0 &&
                 U32(b,68)==0 && U16(b,82)==0 && U64(b,84)==0,"unsupported inode");
            bool folder=(U16(b,80)>>12)==4;
            uint owner=id==2?0u:99u;
            Need(U32(b,72)==owner && U32(b,76)==owner && U16(b,80)==
                 (id==2?0x41fd:id==19 || id>=First && folder?DirectoryMode:FileMode),"owner or mode");
            Need(links[id].Count()==(id==20?2:1),"link count");
            var link=links[id].Single(r=>id!=20 || Id(r)==19);
            Need(Id(link)==U64(b) && (id==20 || link.Value.Length==18 && U16(link.Value,16)==(folder?4:8)),
                "primary directory entry");
            Need(U32(b,56)==(folder?counts[id].Count():links[id].Count()),"inode count");
            bool data=U16(b,92)==2;
            Need(!data || !folder && b.Length>=144,"directory stream or truncated stream");
            byte[] stream=data?b[^40..]:[];
            var runs=extents[id].ToArray();
            var item=new Item(id,b[..92],link,stream,runs);
            Need(item.Inode().AsSpan().SequenceEqual(b),"unsupported xfields or primary name mismatch");
            if(data)
            {
                ulong length=U64(stream);
                Need(length is >0 and <=Capacity && U64(stream,16)==0 &&
                     U64(stream,8)==Round(length) && (ulong)runs.Sum(r=>(long)U64(r.Value))==Round(length),
                     "dstream layout");
                Need(refs.TryGetValue(id,out var count) && count.Value.Length==4 && U32(count.Value,0)==1,
                    "shared or unreferenced stream");
            }
            else Need(!refs.ContainsKey(id) && runs.Length==0,"unexpected stream records");
            nodes.Add(id,item);
        }
        Need(nodes.ContainsKey(2) && nodes.ContainsKey(19) && nodes.ContainsKey(20) &&
             mutable.All(r=>nodes.ContainsKey(Kind(r)==9?U64(r.Value):Id(r))),"missing inode");
        foreach(var node in nodes.Values)
            if(node.Id!=2)CheckParent(node.Id,node.Parent);
        NextObjectId=nextObjectId;
    }

    static ulong Round(ulong length)=>(length+Block-1)/Block*Block;
    // Apple File System Reference (2020-06-22), pp. 74-80, 106-111.
    // As in all editable fixture inodes, xf_used_data counts the padded values
    // alone, despite the description on p.108 also mentioning descriptors.
    static byte[] Pack(byte[] body,ReadOnlySpan<byte> name,ReadOnlySpan<byte> stream)
    {
        int count=stream.IsEmpty?1:2,start=96+4*count,padded=(name.Length+7)&~7;
        int used=padded+stream.Length;
        var value=new byte[start+used];
        body.CopyTo(value,0);
        Put16(value,92,count);Put16(value,94,used);
        value[96]=4;value[97]=2;Put16(value,98,name.Length);
        name.CopyTo(value.AsSpan(start));
        if(count==2)
        {
            value[100]=8;value[101]=32;Put16(value,102,40);
            stream.CopyTo(value.AsSpan(start+padded));
        }
        return value;
    }

    static ImageTreeRecord Record(ulong id,ulong kind,byte[] value)
    {
        var key=new byte[8];
        Put64(key,0,(kind<<60)|id);
        return new(key,value);
    }
    IEnumerable<ImageTreeRecord> Export()
    {
        foreach(var r in frozen)yield return r;
        foreach(var item in nodes.Values)
        {
            yield return Record(item.Id,3,item.Inode());
            if(Movable(item.Id))yield return item.Link;
            if(item.Stream.Length!=0)yield return Record(item.Id,6,[1,0,0,0]);
            foreach(var extent in item.Extents)yield return extent;
        }
    }
    internal ImageTreeRecord[] Records=>ImageTree.Plan(ImageTreeKind.Catalog,Export()).Records;
    internal IReadOnlyDictionary<ulong,byte[]> Contents=>nodes.Values.Where(n=>n.Pending!=null)
        .ToDictionary(n=>n.Id,n=>n.Pending!.ToArray());
}

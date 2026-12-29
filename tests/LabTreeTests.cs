using Apfs.Reader.Images;
using Apfs.Core;
using Apfs.Mount;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabTreeTests(string root)
    {
        var image=File.ReadAllBytes(Path.Combine(root,"fixtures","case_sensitive.img"));
        const string pin="8e7ae7cb2b6d27c48f465635d000aa4a5004cbc21cf5777b681f7369c414ccc2";
        Require(Convert.ToHexStringLower(SHA256.HashData(image))==pin,"lab tree fixture");
        byte[] Block(int n)=>image.AsSpan(n*4096,4096).ToArray();
        static ulong Word(byte[] bytes,int position=0)=>ReadUInt64LittleEndian(bytes.AsSpan(position));
        static byte[] Key(params ulong[] words)
        {
            var bytes=new byte[words.Length*8];
            for(int i=0;i<words.Length;i++)WriteUInt64LittleEndian(bytes.AsSpan(i*8),words[i]);
            return bytes;
        }
        static bool Same(ImageTreeRecord[] a,ImageTreeRecord[] b)=>a.Length==b.Length &&
            a.Zip(b).All(pair=>pair.First.Key.AsSpan().SequenceEqual(pair.Second.Key) &&
                pair.First.Value.AsSpan().SequenceEqual(pair.Second.Value));

        // Obtain all catalog node addresses from a real fixed-width OMAP.
        var map=ImageTree.Decode(ImageTreeKind.ObjectMap,194,4,new Dictionary<ulong,byte[]>{{194,Block(194)}});
        Require(map.Records.Length==5 && map.PageCount==1,"volume OMAP");
        var physical=map.Records.ToDictionary(r=>Word(r.Key),r=>(int)Word(r.Value,8));
        var pages=physical.ToDictionary(p=>p.Key,p=>Block(p.Value));
        Require(pages.All(p=>Word(p.Value,8)==p.Key && Word(p.Value,16)==3),"selected OMAP identity");
        var tree=ImageTree.Decode(ImageTreeKind.Catalog,1028,4,pages);
        Require(tree is {PageCount:4,LongestKey:44,LongestValue:180} && tree.Records.Length==129,
            "original 5 pages compact to 4, retain maxima");
        Require(tree.Records.Count(r=>Word(r.Key)>>60==9)==46,"all real hashed names");
        var rebuilt=ImageTree.Plan(ImageTreeKind.Catalog,tree.Records.Reverse(),tree.LongestKey,tree.LongestValue);
        var ids=new ulong[]{1028,1032,1030,1031};
        var output=rebuilt.Encode(3,ids);
        Require(Same(tree.Records,ImageTree.Decode(ImageTreeKind.Catalog,1028,3,output).Records),"lossless raw catalog");
        var currentMap=ImageTree.Plan(ImageTreeKind.ObjectMap,map.Records.Where(r=>output.ContainsKey(Word(r.Key))));
        var extents=ImageTree.Decode(ImageTreeKind.ExtentRef,94,4,new Dictionary<ulong,byte[]>{{94,Block(94)}});
        Require(extents.Records.Length==9 && extents.LongestValue==20,"fixture extent reference tree");
        var containerMap=ImageTree.Decode(ImageTreeKind.ObjectMap,204,4,new Dictionary<ulong,byte[]>{{204,Block(204)}});
        Require(containerMap.Records.Length==1,"fragmented fixed root");

        // Read-only Core parser control in private RAM. Stand in for the
        // transaction layer with the old page slots and versions. This does
        // not release the fifth slot or create a checkpoint or output file.
        var control=image.ToArray();
        foreach(var pair in output)pair.Value.CopyTo(control,physical[pair.Key]*4096);
        currentMap.Encode(3,[194])[194].CopyTo(control,194*4096);
        extents.Encode(3,[94])[94].CopyTo(control,94*4096);
        containerMap.Encode(4,[204])[204].CopyTo(control,204*4096);
        using var before=new BufferSource(image);
        using var after=new BufferSource(control);
        var old=Open(before);
        var view=Open(after);
        Require(!view.Partial && view.Stats.TreePages==4 && view.Stats.Mappings==4 &&
            view.Allocations==old.Allocations,"independent Core reads compact tree");
        Require(old.Root.Descendants().Select(e=>(e.ObjectId,e.OriginalPath,e.Length,e.Kind,e.Inode))
            .SequenceEqual(view.Root.Descendants().Select(e=>(e.ObjectId,e.OriginalPath,e.Length,e.Kind,e.Inode))),
            "all 44 directory entries and inode metadata preserved");
        foreach(var entry in old.Root.Descendants().Where(e=>e.Readable && !e.UsesCompression))
            Require(old.ComputeHash(entry)==view.ComputeHash(view.Find(entry.Path)!),"unchanged data "+entry.Path);

        static ImageTreeRecord Opaque(int i)=>new(Key(0xe000000000000000UL+(ulong)i,0xdeaf),new byte[924]);
        void RoundTrip(ImageTreeKind kind,ImageTreeRecord[] records,int minimumLevel)
        {
            var plan=ImageTree.Plan(kind,records.Reverse());
            var addresses=Enumerable.Range(0,plan.PageCount).Select(i=>(ulong)(4096+i*3)).ToArray();
            var encoded=plan.Encode(5,addresses);
            Require(ReadUInt16LittleEndian(encoded[4096].AsSpan(34))>=minimumLevel,"split height "+kind);
            Require(encoded.Values.All(b=>Bytes.Valid(b)),"all node checksums "+kind);
            var loaded=ImageTree.Decode(kind,4096,5,encoded);
            Require(Same(records,loaded.Records),"all split records "+kind);
            Require(loaded.Encode(5,addresses).All(kv=>encoded[kv.Key].AsSpan().SequenceEqual(kv.Value)),
                "deterministic repack "+kind);
            // A separate parser validates offsets, key sizes, physical vs
            // virtual child identity and all separators at every depth.
            var remaining=encoded.Keys.ToHashSet();
            var actual=new List<ImageTreeRecord>();
            void Read(ulong oid,int? level)
            {
                Require(remaining.Remove(oid),"no repeated pointer "+oid);
                var page=encoded[oid];
                uint subtype=kind switch{ImageTreeKind.Catalog=>14,ImageTreeKind.ObjectMap=>11,_=>15};
                var parsed=new TreePage(page,(long)oid,level==null,kind==ImageTreeKind.ObjectMap,level,subtype);
                for(int i=0;i<parsed.Count;i++)
                {
                    if(parsed.Leaf)actual.Add(new(parsed.Key(i).ToArray(),parsed.Value(i).ToArray()));
                    else
                    {
                        int first=actual.Count;
                        Read(ReadUInt64LittleEndian(parsed.Value(i)),parsed.Level-1);
                        Require(parsed.Key(i).SequenceEqual(actual[first].Key),"exact separator");
                    }
                }
            }
            Read(4096,null);
            Require(remaining.Count==0 && Same(records,actual.ToArray()),"Core cross-reader "+kind);
            var small=ImageTree.Plan(kind,loaded.Records.Take(1),loaded.LongestKey,loaded.LongestValue);
            Require(small.PageCount==1 && ImageTree.Decode(kind,4096,6,small.Encode(6,[4096])).Records.Length==1,
                "collapse to leaf "+kind);
            var empty=ImageTree.Plan(kind,[],loaded.LongestKey,loaded.LongestValue);
            var emptyPages=empty.Encode(7,[4096]);
            Require(System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(emptyPages[4096].AsSpan(42))>=8,
                "empty root reserves space for keys and table");
            var decoded=ImageTree.Decode(kind,4096,7,emptyPages);
            Require(decoded.Records.Length==0 && decoded.LongestKey==loaded.LongestKey &&
                decoded.LongestValue==loaded.LongestValue,"empty tree high-water marks");
            Console.WriteLine($"LAB  {kind}: {records.Length} rows in {encoded.Count} pages");
        }

        RoundTrip(ImageTreeKind.Catalog,Enumerable.Range(1,1450).Select(Opaque).ToArray(),2);
        RoundTrip(ImageTreeKind.ObjectMap,Enumerable.Range(1,17000).Select(i=>
            new ImageTreeRecord(Key((ulong)(1024+i/2),(ulong)(1+i%2)),Key(4096UL<<32,(ulong)i))).ToArray(),2);
        RoundTrip(ImageTreeKind.ExtentRef,Enumerable.Range(1,16000).Select(i=>
            new ImageTreeRecord(Key((2UL<<60)|(ulong)(uint)i),new byte[20])).ToArray(),1);
        var multiple=new[]{new ImageTreeRecord(Key((8UL<<60)+30,0),Key(4096,205,0)),
            new ImageTreeRecord(Key((8UL<<60)+30,4096),Key(4096,208,0))};
        RoundTrip(ImageTreeKind.Catalog,multiple,0);
        var mutable=Opaque(7);
        mutable.Value[4]=27;
        var retained=ImageTree.Plan(ImageTreeKind.Catalog,[mutable]);
        mutable.Value[4]=5;
        retained.Records[0].Value[4]=11;
        Require(retained.Records[0].Value[4]==27,"opaque bytes detached at both boundaries");

        ImageTreeRecord Name(string value)=>new(ImageTree.DirectoryKey(2,value),new byte[18]);
        void Invalid(Action test,string message)=>Reject<InvalidDataException>(test,message);
        Require(ImageTree.Plan(ImageTreeKind.Catalog,[Name("a"),Name("A")]).Records.Length==2,"case-sensitive names");
        Invalid(()=>ImageTree.Plan(ImageTreeKind.Catalog,[Name("é"),Name("e\u0301")]),"NFC/NFD duplicate");
        Invalid(()=>ImageTree.Plan(ImageTreeKind.Catalog,[Name("13976149490633136"),Name("30014987371679333")]),
            "real 22-bit collision with distinct names");
        Invalid(()=>Name("a\0b"),"interior NUL");
        Invalid(()=>Name(new string('x',1023)),"drec length");
        Require(Name(new string('x',963)).Key.Length==976,"maximum index key");
        Invalid(()=>Name(new string('x',964)),"minimum of four index slots");
        var limit=Enumerable.Range(0,112)
            .Select(i=>new ImageTreeRecord(Key(1024u+(uint)i,1),Key(4096UL<<32,1))).ToArray();
        Require(ImageTree.Plan(ImageTreeKind.ObjectMap,limit.Take(111)).PageCount==1 &&
            ImageTree.Plan(ImageTreeKind.ObjectMap,limit).PageCount==3,"fixed root footer overflow");
        RoundTrip(ImageTreeKind.ObjectMap,limit,1);
        var bad=Name("abc");
        bad.Key[11]^=1;
        Invalid(()=>ImageTree.Plan(ImageTreeKind.Catalog,[bad]),"incorrect name hash");
        Invalid(()=>ImageTree.Plan(ImageTreeKind.Catalog,[Opaque(1),Opaque(1)]),"unknown secondary comparator");
        Invalid(()=>ImageTree.Plan(ImageTreeKind.Catalog,[new(Key(3UL<<60|1),new byte[4096])]),"oversize record");
        Invalid(()=>ImageTree.Plan(ImageTreeKind.ObjectMap,[new(Key(1028,3),new byte[8])]),"wrong fixed length");
        Invalid(()=>tree.Encode(5,[1028,1031,1032,1031]),"duplicate IDs");
        Invalid(()=>tree.Encode(5,[1028]),"missing IDs");
        Invalid(()=>tree.Encode(5,[192,195,196,197]),"physical IDs for virtual nodes");
        Invalid(()=>ImageTree.Decode(ImageTreeKind.Catalog,1028,2,pages),"future node");
        Invalid(()=>ImageTree.Decode(ImageTreeKind.Catalog,1028,3,output.Where(p=>p.Key!=1032)
            .ToDictionary(p=>p.Key,p=>p.Value)),"missing page");
        void Broken(int oid,int offset,ushort value,string reason,bool seal=true)
        {
            var clone=output.ToDictionary(k=>k.Key,v=>v.Value.ToArray());
            var page=clone[(ulong)oid];
            WriteUInt16LittleEndian(page.AsSpan(offset),value);
            if(seal)FixtureChecksum(page);
            Invalid(()=>ImageTree.Decode(ImageTreeKind.Catalog,1028,3,clone),reason);
        }
        Broken(1028,1000,12,"bad checksum",false);
        Broken(1028,32,9,"hashed node incompatible");
        Broken(1028,4056,0x12,"wrong storage flags");
        Broken(1028,4080,128,"key total");
        Broken(1028,4088,3,"page total");
        Broken(1028,4072,8,"max key smaller than real key");
        Broken(1028,4048,1028,"child cycle");
        Broken(1028,4048,1030,"wrong child separator");
        Broken(1032,34,1,"child level");
        Broken(1032,42,65535,"table bounds");
        Broken(1032,44,0,"key area");
        Broken(1032,46,4096,"free space");
        Broken(1032,48,0,"forged free list");
        Broken(1032,64,0,"overlapping keys");
        Broken(1032,60,0,"bad value offset");
        var damaged=pages.ToDictionary(p=>p.Key,p=>p.Value.ToArray());
        WriteUInt16LittleEndian(damaged[1028].AsSpan(202),82); // first free fragment points to itself
        FixtureChecksum(damaged[1028]);
        Invalid(()=>ImageTree.Decode(ImageTreeKind.Catalog,1028,4,damaged),"free list cycle");
        var unsorted=output.ToDictionary(p=>p.Key,p=>p.Value.ToArray());
        var leaf=unsorted[1032];
        var first=leaf.AsSpan(64,8).ToArray();
        leaf.AsSpan(72,8).CopyTo(leaf.AsSpan(64));
        first.CopyTo(leaf,72);
        FixtureChecksum(leaf);
        Invalid(()=>ImageTree.Decode(ImageTreeKind.Catalog,1028,3,unsorted),"unsorted leaf");
        var extra=output.ToDictionary(p=>p.Key,p=>p.Value.ToArray());
        extra.Add(1033,pages[1033]);
        WriteUInt64LittleEndian(extra[1028].AsSpan(4088),5);
        FixtureChecksum(extra[1028]);
        Invalid(()=>ImageTree.Decode(ImageTreeKind.Catalog,1028,3,extra),"unreachable page");
        Require(Convert.ToHexStringLower(SHA256.HashData(image))==pin,"fixture untouched");
        Console.WriteLine("PASS  APFS lab tree, fixture repack, splits, merges, aliases and rejection cases");
    }
}

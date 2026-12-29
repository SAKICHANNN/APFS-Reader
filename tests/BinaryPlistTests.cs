using Apfs.Core;
using Apfs.Reader;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    // Prepare with python -B tools/binary-plist-fixtures.py. Both formats
    // wrap the same local APFS sample. No mount or external input is needed.
    internal static void TestBinaryPlist(string root)
    {
        string dir=Path.Combine(root,"binary-plist");
        BinaryObjects();
        BinaryTables();
        BinaryLayouts(dir);
        BinaryImages(dir,Path.Combine(root,"sample","DemoTimeline.apfs"));
        Console.WriteLine($"PASS  {count:N0} binary plist checks");
    }

    static void BinaryImages(string dir,string path)
    {
        Require(Digest(path).ToLowerInvariant()==TimelineLogical,"known APFS timeline");
        using var plain=new ImageSource(path);
        var original=Open(plain);
        foreach(var name in new[]{"binary","xml"})
        foreach(bool bundle in new[]{false,true})
        {
            string file=Path.Combine(dir,name+(bundle?".sparsebundle":".dmg"));
            using var image=bundle?null:new ImageSource(file);
            using ISource source=bundle?new SparseBundle(file):UdifSource.Open(image!,default);
            Require(source.Length==plain.Length,"logical image size");
            foreach(int p in new[]{0,65536-9,6*65536-11,10*65536-19,(int)plain.Length-95})
            {
                var bytes=new byte[95];
                var expected=new byte[95];
                plain.Read(p,expected);
                source.Read(p,bytes);
                Require(expected.AsSpan().SequenceEqual(bytes),"unaligned table and band boundaries");
            }
            using var session=Session.Image(file);
            var selection=session.Inspect(session.Layout.Single()).Selection;
            var catalog=session.Read(selection.Volumes.Single());
            Require(!catalog.NeedsAttention && catalog.Stats.ReadableFiles==11,"APFS catalog");
            foreach(var e in original.Root.Descendants().Where(e=>e.Readable))
                Require(Contents(catalog,e.Path).AsSpan().SequenceEqual(Contents(original,e.Path)),e.Path);
            var result=session.CheckImage();
            string stored=bundle?File.ReadAllText(Path.Combine(dir,name+".sha256")):Digest(file).ToLowerInvariant();
            Require(result.LogicalSha256==TimelineLogical && result.StoredSha256==stored && !session.Failed,
                "logical bytes and stored representation");
            if(bundle)Require(result.Sparse is {HasBackup:true,LogicalBands:64,SuppliedBands:8,BandBytes:65536} &&
                result.Sparse.ShortTailBytes>0,"mixed format backup accepted");
            else Require(result is {Dmg:{MasterVerified:true,Tables:2},StoredCrcVerified:true,TablesVerified:2}
                && result.LogicalBytesWithCrc==plain.Length,"UDIF checked both Zlib streams");
            Console.WriteLine($"PASS  {name} {(bundle?"sparsebundle":"UDIF")} APFS files and SHA-256 {result.LogicalSha256}");
        }

        // Retain all existing integrity and cancellation checks for binary indexes.
        var bytesOnDisk=File.ReadAllBytes(Path.Combine(dir,"binary.dmg"));
        using var raw=new BufferSource(bytesOnDisk);
        var map=UdifMap.Inspect(raw,default)!;
        int offset=(int)map.XmlOffset;
        var plist=bytesOnDisk.AsSpan(offset,map.XmlLength);
        Require(plist.StartsWith("bplist00"u8) && plist[^26]==4 && plist[^25]==2,"wide offsets and object refs");
        using var cancelled=new CancellationTokenSource();
        raw.ReadTrace=(p,_)=>{if(p==offset)cancelled.Cancel();};
        Reject<OperationCanceledException>(()=>UdifMap.Inspect(raw,cancelled.Token),"cancel after metadata read");
        raw.ReadTrace=null;
        using var src=new UdifSource(raw,map);
        int table=plist.IndexOf("mish"u8);
        Require(table>=0,"first binary table");
        raw.ChangeByteForTest(offset+table+72);
        Reject<InvalidDataException>(()=>UdifMap.Inspect(raw,default),"bad master CRC");
        Reject<IOException>(()=>src.BeginPass(true,default),"changed binary index invalidates the view");
        raw.ChangeByteForTest(offset+table+72);
        raw.ChangeByteForTest(0);
        Reject<IOException>(()=>ImageVerification.Run(src,default,null),"changed data fails stored CRC");
        WriteInt64BigEndian(bytesOnDisk.AsSpan(bytesOnDisk.Length-512+224),UdifPlist.MaxLength+1L);
        Reject<InvalidDataException>(()=>UdifMap.Inspect(raw,default),"oversized metadata before allocation");
    }

    static void BinaryLayouts(string dir)
    {
        BundleLayout Parse(string name)=>BundleLayout.Parse(File.ReadAllBytes(Path.Combine(dir,name+".plist")));
        Require(Parse("largest")==new BundleLayout(long.MaxValue-511,1L<<31),"positive signed and unsigned sizes");
        Require(Parse("shared")==new BundleLayout(32768,32768),"deduplicated 16-bit integer");
        foreach(string name in new[]{"negative","partial","bool","float","text","nested"})
            Reject<InvalidDataException>(()=>Parse(name),"invalid bundle "+name);
        foreach(string name in new[]{"overflow","flags","path","wrong-type","wrong-version"})
            Reject<NotSupportedException>(()=>Parse(name),"unsupported bundle "+name);
        var tooBig=new byte[BundleLayout.PlistLimit+1];
        "bplist00"u8.CopyTo(tooBig);
        Reject<NotSupportedException>(()=>BundleLayout.Parse(tooBig),"binary Info.plist size cap");
        Reject<InvalidDataException>(()=>new SparseBundle(Path.Combine(dir,"conflict.sparsebundle")).Dispose(),
            "inconsistent binary backup");
        Reject<NotSupportedException>(()=>new SparseBundle(Path.Combine(dir,"locked.sparsebundle")).Dispose(),
            "nonempty marker blocks binary metadata");
        Console.WriteLine("PASS  binary sparsebundle types, bounds, backup, marker and path restrictions");
    }

    // Deliberately non-canonical encodings and corruptions that plistlib
    // cannot produce. References are supplied as raw bytes by each test.
    static byte[] ObjectTable(byte[][] objects,int top=0,int width=4,int references=1)
    {
        int table=8+objects.Sum(o=>o.Length);
        byte[] bytes=new byte[table+objects.Length*width+32];
        "bplist00"u8.CopyTo(bytes);
        var trailer=bytes.AsSpan(^32);
        trailer[6]=(byte)width;
        trailer[7]=(byte)references;
        WriteInt64BigEndian(trailer[8..],objects.Length);
        WriteInt64BigEndian(trailer[16..],top);
        WriteInt64BigEndian(trailer[24..],table);
        int at=8;
        for(int i=0;i<objects.Length;i++)
        {
            for(int j=0;j<width;j++)
                bytes[table+i*width+width-j-1]=(byte)((ulong)at>>(8*j));
            objects[i].CopyTo(bytes,at);
            at+=objects[i].Length;
        }
        return bytes;
    }

    static void BinaryObjects()
    {
        byte[] root=[0xd1,1,2],key=[0x51,0x6b];
        byte[] Wrap(params byte[][] values)=>ObjectTable([root,key,..values]);
        static void Bad(byte[] bytes)=>Reject<InvalidDataException>(()=>BinaryPlist.Read(bytes),"invalid object graph");
        var small=ObjectTable([root,key,[0x08]],width:1);
        Require(BinaryPlist.Read(small)["k"] is false,"single-byte offsets");
        foreach(var (index,value) in new (Index Index,byte Value)[]{
            (^32,1),(^26,0),(^26,9),(^25,0),(^25,255),(^17,0),(^24,255),(^9,3),(^16,255),(^8,255),
            (^1,0),(^1,13),(^1,15),(^35,7),(^35,14),(^34,8),(^34,10),(^33,12),(9,3),(10,255)})
        {
            var damaged=small.ToArray();
            damaged[index]=value;
            Bad(damaged);
        }
        Bad(small[..^1]);
        Bad([..small,0]);
        Reject<NotSupportedException>(()=>BinaryPlist.Read("bplist00"u8.ToArray()),"truncated header");
        Reject<NotSupportedException>(()=>BinaryPlist.Read([.."bplist01"u8,..small[8..]]),"version");
        Bad(ObjectTable([[0xa0]]));
        Bad(ObjectTable([[0xd0],[0x08]])); // orphan
        Bad(ObjectTable([[0xd1,1,2],[0x08],[0x09]]));
        Bad(ObjectTable([[0xd2,1,2,3,3],key,[0x61,0,0x6b],[0x08]])); // equal ASCII and UTF-16 keys
        Bad(ObjectTable([[0xd1,1,2],[0x5f,0x11,1,1,..new byte[257]],[0x09]]));
        Bad(Wrap([0x51,0xff]));
        Bad(Wrap([0x61,0xd8,0x00]));
        Bad(Wrap([0x61,0]));
        Bad(Wrap([0x43,1,2]));
        Bad(Wrap([0x4f,0x09,0]));
        Bad(Wrap([0x4f,0x13,255,255,255,255,255,255,255,255]));
        Bad(Wrap([0xdf,0x12,127,255,255,255]));
        Bad(Wrap([0xaf,0x12,0,1,0xd4,0xc0,..new byte[120_000]]));
        Bad(Wrap([0x5f,0x12,0,0x40,0,0,..new byte[4*1024*1024]]));
        Bad(Wrap([0x13,1]));
        Bad(Wrap([0x09,0x00]));
        Bad(Wrap([0xa1,0]));
        Bad(Wrap([0xa1,2]));
        Bad(Wrap([0xa1,3],[0xa1,2]));
        foreach(byte marker in new byte[]{0x00,0x14,0x1f,0x71,0x80,0xb0,0xc0,0xff})
            Reject<NotSupportedException>(()=>BinaryPlist.Read(Wrap([marker,0])),"unsupported marker");

        var unicode=ObjectTable([[0x61,0,0x6b],[0x62,0xd8,0x3c,0xdf,0x0a,0x0f],[0xd1,0,1]],top:2,width:8);
        Require(BinaryPlist.Read(unicode)["k"] is "🌊","nonzero root, UTF-16, fill and 64-bit offsets");
        var swapped=ObjectTable([root,key,[0x10,255]],width:1);
        (swapped[^34],swapped[^33])=(swapped[^33],swapped[^34]);
        (swapped[9],swapped[10])=(swapped[10],swapped[9]);
        Require(BinaryPlist.Read(swapped)["k"] is 255L,"non-monotone object offsets and unsigned byte");
        byte[] wide=[0xd1,0,0,0,0,0,0,0,1,0,0,0,0,0,0,0,2];
        Require(BinaryPlist.Read(ObjectTable([wide,key,[0x09]],references:8))["k"] is true,"64-bit references");
        wide[1]=255;
        Bad(ObjectTable([wide,key,[0x09]],references:8));
        var repeated=BinaryPlist.Read(Wrap([0xa2,3,3],[0xa1,4],[0x09]));
        Require(repeated["k"] is object[] pair && ReferenceEquals(pair[0],pair[1]),"shared subgraph parsed once");
        var chain=new List<byte[]>{root,key};
        for(byte i=3;i<=32;i++)chain.Add([0xa1,i]);
        Require(BinaryPlist.Read(ObjectTable([..chain,[0x09]]))["k"] is object[],"depth 32");
        Bad(ObjectTable([..chain,[0xa1,33],[0x09]]));
        chain[2]=[0xa2,3,4];
        chain[3]=[0xa1,32];
        chain[31]=[0xa1,3];
        Require(BinaryPlist.Read(ObjectTable([..chain,[0x09]]))["k"] is object[],"shared subtree at depth 32");
        chain[31]=[0xa1,33];
        Bad(ObjectTable([..chain,[0x09],[0xa1,3]])); // depth 33 via the same cached subtree
        var dag=new List<byte[]>{root,key};
        for(byte i=3;i<=20;i++)dag.Add([0xa2,i,i]);
        Bad(ObjectTable([..dag,[0x09]])); // exponential expansion
        Console.WriteLine("PASS  offsets, widths, bounds, Unicode, duplicate keys, cycles, shared DAG and depth");
    }

    static void BinaryTables()
    {
        static byte[] Rows(int count,int size,byte tag=0x4f)=>ObjectTable([
            [0xd1,1,2],[0x5d,.."resource-fork"u8],[0xd1,3,4],[0x54,.."blkx"u8],
            [0xaf,0x11,(byte)(count>>8),(byte)count,..Enumerable.Repeat((byte)5,count)],
            [0xd1,6,7],[0x54,.."Data"u8],[tag,0x11,(byte)(size>>8),(byte)size,..new byte[size]]]);
        int seen=0;
        void Invalid(byte[] data)=>Reject<InvalidDataException>(()=>UdifPlist.Visit(data,_=>seen++,default),
            "bad table type, count, byte total or path");
        Invalid(Rows(0,1));
        Invalid(Rows(1,0));
        Invalid(Rows(1,1,0x5f));
        Invalid(Rows(4097,1));
        Invalid(Rows(4096,8193)); // one shared data blob, over 32 MiB of logical table bytes
        var decoy=Rows(1,8);
        decoy[decoy.AsSpan().IndexOf("blkx"u8)]++;
        Invalid(decoy);
        Require(seen==0,"validate the binary table list before callbacks");
        var max=Rows(4096,8192);
        UdifPlist.Visit(max,_=>seen++,default);
        Require(seen==4096,"inclusive table and byte limits");
        using var stop=new CancellationTokenSource();
        seen=0;
        Reject<OperationCanceledException>(()=>UdifPlist.Visit(max,_=>{seen++;stop.Cancel();},stop.Token),
            "cancel between table visits");
        Require(seen==1,"cancel before second table");
        Console.WriteLine("PASS  strict UDIF lookup, shared table byte accounting and cancellation");
    }
}

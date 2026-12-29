using Apfs.Reader.Images;
using Apfs.Core;
using Apfs.Mount;
using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabFreshCatalogTests(string root)
    {
        const ulong stamp=1_700_000_000_000_000_000;
        const long limit=64L<<30;
        static ulong U64(byte[] b,int i=0)=>ReadUInt64LittleEndian(b.AsSpan(i));
        static uint U32(byte[] b,int i)=>ReadUInt32LittleEndian(b.AsSpan(i));
        static ushort U16(byte[] b,int i)=>ReadUInt16LittleEndian(b.AsSpan(i));
        static FreshItem Item(ulong id,ulong parent,string name,long size=0,bool folder=false)=>
            new(id,parent,name,folder,size,stamp+1,stamp+2,stamp+3,stamp+4);
        static FreshCatalog Build(IEnumerable<FreshItem> entries,ulong first=200,ulong time=stamp)=>
            FreshCatalog.Build(entries,first,time);

        static string Digest(ImageTreeRecord[] rows)
        {
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> sizes=stackalloc byte[8];
            foreach(var row in rows)
            {
                WriteInt32LittleEndian(sizes,row.Key.Length);
                WriteInt32LittleEndian(sizes[4..],row.Value.Length);
                hash.AppendData(sizes);
                hash.AppendData(row.Key);
                hash.AppendData(row.Value);
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        static void RoundTrip(ImageTreeKind kind,ImageTreeRecord[] rows,bool split=false)
        {
            var plan=ImageTree.Plan(kind,rows.Reverse());
            Require(!split || plan.PageCount>1,"fresh split "+kind);
            var ids=Enumerable.Range(0,plan.PageCount).Select(i=>1027UL+(ulong)i).ToArray();
            var pages=plan.Encode(1,ids);
            Require(pages.Values.All(p=>p.Length==4096 && Bytes.Valid(p)),"fresh page checksums "+kind);
            var loaded=ImageTree.Decode(kind,ids[0],1,pages);
            Require(loaded.PageCount==plan.PageCount && Digest(loaded.Records)==Digest(rows),
                "fresh key order, count and round trip "+kind);
        }

        // Independently read block 66 of nativeblank-4MiB.apfs (SHA-256
        // 3c3957203aaae9ea171253a7a235f27dd62393e38a1036c53072b39d359c6cdd).
        // Normalize only the two drec and eight inode timestamps to stamp.
        // Hash each raw (key,value) prefixed with its two little-endian u32 lengths.
        var empty=Build([]);
        Require(empty is {Files:0,Directories:0,NextObjectId:16,DataBlocks:0,Records.Length:4,
                DataStarts.Count:0,Extents.Length:0} &&
            Digest(empty.Records)=="4ce526d6d01a76bf4dc9d78be4a23a73ade143fd944aec33b8d2773ca5b4cc06",
            "fresh blank catalog external vector");
        RoundTrip(ImageTreeKind.Catalog,empty.Records);

        var plain=Item(16,2,"hidden.bin",11);
        var flagged=plain with{Hidden=true};
        Reject<InvalidDataException>(()=>Build([flagged]),"fixed transaction catalog refuses hidden items");
        byte[] Inode(FreshItem item)=>FreshCatalog.Build([item],200,stamp,standalone:true).Records
            .Single(r=>U64(r.Key)==((3UL<<60)|16)).Value;
        byte[] visible=Inode(plain),hidden=Inode(flagged);
        Require(U64(visible,48)==0x8000 && U64(hidden,48)==0x8000 && U32(visible,68)==0 &&
            U32(hidden,68)==0x8000,"UF_HIDDEN and INODE_NO_RSRC_FORK are separate fields");
        hidden[69]=0;
        Require(visible.SequenceEqual(hidden),"only bit 15 of bsd_flags changes on disk");
        var locked=plain with{ReadOnly=true};
        Reject<InvalidDataException>(()=>Build([locked]),"fixed transaction catalog refuses ReadOnly");
        Reject<InvalidDataException>(()=>Inode(Item(16,2,"folder",folder:true) with{ReadOnly=true}),
            "ReadOnly folder is not a file permission change");
        var readOnly=Inode(locked);
        Require(U16(visible,80)==0x81a4 && U16(readOnly,80)==0x8124 &&
            U16(Inode(flagged with{ReadOnly=true}),80)==0x8124,"regular 0644 and 0444 modes");
        readOnly[80]|=0x80;
        Require(visible.SequenceEqual(readOnly),"only owner write permission changes on disk");
        var hinted=plain with{FileHints=0x2100};
        Reject<InvalidDataException>(()=>Build([hinted]),"no Windows hints in transaction catalog");
        Reject<InvalidDataException>(()=>Inode(plain with{FileHints=8}),"reserved flags refused in private data");
        Reject<InvalidDataException>(()=>Inode(Item(16,2,"dir",folder:true) with{FileHints=0x100}),
            "no temporary directory");
        var record=FreshCatalog.Build([hinted],200,stamp,standalone:true).Records
            .Single(r=>U64(r.Key)==((4UL<<60)|16));
        Require(U16(record.Key,8)==record.Key.Length-10 &&
            record.Key.AsSpan(10).SequenceEqual("APFSReader.WindowsFileHints\0"u8) &&
            record.Value.AsSpan().SequenceEqual(new byte[]{2,0,12,0,65,80,70,83,87,73,78,49,0,33,0,0}),
            "exact APFS inline attribute key and value");
        Require(WindowsFileHints.Decode(record.Value.AsSpan(4),false)==0x2100 &&
            WindowsFileHints.Decode(record.Value.AsSpan(4),true)==0 &&
            WindowsFileHints.Decode(record.Value.AsSpan(5),false)==0,"hint length and target kind");
        foreach(int index in new[]{4,11,12,15})
        {
            var altered=record.Value.ToArray();
            altered[index]^=1;
            Require(WindowsFileHints.Decode(altered.AsSpan(4),false)==0,"ignore unknown marker version or bits");
        }
        foreach(bool folder in new[]{false,true})
        foreach(uint flags in new uint[]{0,4,0x100,0x104,0x2000,0x2004,0x2100,0x2104,0x2105,0x4004})
        {
            bool valid=flags!=0 && (flags&~(folder?0x2004u:0x2104u))==0;
            var raw=new byte[12];
            if(!valid)
                Reject<InvalidDataException>(()=>WindowsFileHints.Write(raw,flags,folder),"unknown or misplaced hint");
            else
            {
                WindowsFileHints.Write(raw,flags,folder);
                Require(raw.AsSpan(0,8).SequenceEqual((flags&4)==0?"APFSWIN1"u8:"APFSWIN2"u8) &&
                    U32(raw,8)==flags && WindowsFileHints.Decode(raw,folder)==flags,"canonical Windows attribute");
            }
            WriteUInt32LittleEndian(raw.AsSpan(8),flags);
            foreach(string marker in new[]{"APFSWIN1","APFSWIN2","APFSWIN3"})
            {
                Encoding.ASCII.GetBytes(marker,raw);
                bool accepted=valid && marker==((flags&4)==0?"APFSWIN1":"APFSWIN2");
                Require(WindowsFileHints.Decode(raw,folder)==(accepted?flags:0),"version-specific Windows mask");
            }
        }
        RoundTrip(ImageTreeKind.ExtentRef,empty.Extents);

        FreshItem[] input=[Item(16,2,"Dir",folder:true),Item(17,18,"é.txt",1),
            Item(18,16,"子目录",folder:true),Item(19,2,"file",4096),Item(20,16,"file",4097),
            Item(21,2,"File"),Item(22,2,"empty",folder:true)];
        var sample=Build(input.Reverse());
        Require(sample is {Files:4,Directories:3,DataBlocks:4,NextObjectId:23,Records.Length:24,
                Extents.Length:3,DataStarts.Count:3} && sample.DataStarts[17]==200 &&
            sample.DataStarts[19]==201 && sample.DataStarts[20]==202,"fresh deterministic allocation");
        var ordered=Build(input);
        Require(Digest(sample.Records)==Digest(ordered.Records) && Digest(sample.Extents)==Digest(ordered.Extents),
            "fresh input order independent");
        ImageTreeRecord Row(ulong id,ulong kind)=>sample.Records.Single(r=>U64(r.Key)==((kind<<60)|id));
        Require(U32(Row(2,3).Value,56)==4 && U32(Row(3,3).Value,56)==0,"special directory counts");
        foreach(var item in input)
        {
            var body=Row(item.Id,3).Value;
            var link=sample.Records.Single(r=>U64(r.Key)==((9UL<<60)|item.Parent) && U64(r.Value)==item.Id);
            var name=Encoding.UTF8.GetBytes(item.Name+"\0");
            int fields=item.Length>0?2:1;
            int padded=(name.Length+7)&~7;
            int start=96+4*fields;
            int used=padded+(item.Length>0?40:0);
            Require(link.Key.AsSpan(12).SequenceEqual(name) && (U32(link.Key,8)&1023)==name.Length &&
                link.Value.Length==18 && U64(link.Value,8)==item.Created && U16(link.Value,16)==(item.Folder?4:8),
                "directory name, time and type "+item.Id);
            Require(U64(body)==item.Parent && U64(body,8)==item.Id && U64(body,16)==item.Created &&
                U64(body,24)==item.Modified && U64(body,32)==item.Changed && U64(body,40)==item.Accessed &&
                U64(body,48)==0x8000 && U32(body,56)==(item.Folder?input.Count(e=>e.Parent==item.Id):1) &&
                U16(body,80)==(item.Folder?0x41ed:0x81a4),"fresh inode fields "+item.Id);
            Require(body.Length==start+used && U16(body,92)==fields && U16(body,94)==used &&
                U16(body,96)==0x0204 && U16(body,98)==name.Length && body.AsSpan(start,name.Length).SequenceEqual(name) &&
                !body.AsSpan(start+name.Length,padded-name.Length).ContainsAnyExcept((byte)0),"inode xfields "+item.Id);
            if(item.Length==0)
            {
                Require(!sample.DataStarts.ContainsKey(item.Id),"no run for empty file or folder");
                continue;
            }
            ulong bytes=(ulong)item.Length,blocks=(bytes+4095)/4096,physical=sample.DataStarts[item.Id];
            int d=start+padded;
            Require(U16(body,100)==0x2008 && U16(body,102)==40 && U64(body,d)==bytes &&
                U64(body,d+8)==4096*blocks && U64(body,d+16)==0 && U64(body,d+24)==bytes && U64(body,d+32)==0 &&
                U32(Row(item.Id,6).Value,0)==1,"single unencrypted stream "+item.Id);
            var run=Row(item.Id,8);
            var owner=sample.Extents.Single(r=>U64(r.Key)==((2UL<<60)|physical));
            Require(U64(run.Key,8)==0 && U64(run.Value)==4096*blocks && U64(run.Value,8)==physical &&
                U64(run.Value,16)==0 && U64(owner.Value)==((1UL<<60)|blocks) && U64(owner.Value,8)==item.Id &&
                U32(owner.Value,16)==1,"bidirectional ownership "+item.Id);
        }
        RoundTrip(ImageTreeKind.Catalog,sample.Records);
        RoundTrip(ImageTreeKind.ExtentRef,sample.Extents);

        var many=new List<FreshItem>();
        ulong next=16;
        for(int d=0;d<30;d++)
        {
            ulong folder=next++;
            many.Add(Item(folder,2,$"folder-{d}",folder:true));
            for(int j=0;j<60;j++)many.Add(Item(next++,folder,$"entry-{j}",4097));
        }
        var split=Build(many);
        Require(split is {Files:1800,Directories:30,DataBlocks:3600,Extents.Length:1800,Records.Length:7264} &&
            split.DataStarts[next-1]==3798,"large catalog accounting");
        RoundTrip(ImageTreeKind.Catalog,split.Records,true);
        RoundTrip(ImageTreeKind.ExtentRef,split.Extents,true);

        var file=Item(16,2,"a",1);
        var max=Build([file with {Length=limit}]);
        Require(max.DataBlocks==1UL<<24 && U64(max.Extents.Single().Value)==((1UL<<60)|(1UL<<24)),
            "64 GiB data plan has no payload allocation");
        static FreshItem[] Deep(int n)=>Enumerable.Range(0,n).Select(i=>
            Item((ulong)i+16,i==0?2:(ulong)i+15,"d",folder:true)).ToArray();
        Require(Build(Deep(256)).Directories==256,"max depth");
        static void Bad(string reason,params FreshItem[] entries)=>
            Reject<InvalidDataException>(()=>Build(entries),"fresh rejection "+reason);
        Bad("depth",Deep(257));
        Bad("missing ID",file with {Id=17});
        Bad("reserved ID",file with {Id=3});
        Bad("duplicate ID",file,file);
        Bad("null",new FreshItem[]{null!});
        Bad("self",Item(16,16,"self",folder:true));
        Bad("cycle",Item(16,17,"a",folder:true),Item(17,16,"b",folder:true));
        Bad("missing parent",file with {Parent=500});
        Bad("private directory",file with {Parent=3});
        Bad("parent not directory",file,Item(17,16,"b"));
        Bad("zero timestamp",file with {Accessed=0});
        Bad("time overflow",file with {Changed=ulong.MaxValue});
        Bad("negative size",file with {Length=-1});
        Bad("nonempty folder",file with {Folder=true});
        Bad("file too large",file with {Length=limit+1});
        Bad("combined aligned size",file with {Length=limit-1},Item(17,2,"b",1));
        Bad("same spelling",file,Item(17,2,"a"));
        Bad("canonical alias",file with {Name="é"},Item(17,2,"e\u0301"));
        Bad("distinct CRC bucket collision",file with {Name="13976149490633136"},Item(17,2,"30014987371679333"));
        foreach(var bad in new[]{"",".","..","a/b","a\0b","\ud800","\udfff","\ufffe",new string('x',256)})
            Bad("invalid component",file with {Name=bad});
        Reject<InvalidDataException>(()=>Build([],time:0),"invalid special timestamp");
        Reject<InvalidDataException>(()=>Build([],0),"block zero");
        Reject<InvalidDataException>(()=>Build([],ulong.MaxValue),"block overflow");
        Reject<InvalidDataException>(()=>Build([file with {Length=4097}],(ulong)long.MaxValue/4096-1),
            "unrepresentable byte end");
        Reject<InvalidDataException>(()=>Build(Enumerable.Repeat(file,100001)),"too many entries");
        Console.WriteLine("PASS  fresh APFS catalog, independent empty vector, multi-page trees and extent ownership");
    }
}

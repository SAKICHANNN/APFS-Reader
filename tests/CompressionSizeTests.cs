using Apfs.Core;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void CompressionSizeTests(string root)
    {
        const ulong hasSize=0x40000;
        const string embedded="读取测试/内联压缩.txt",external="读取测试/外部压缩.txt";
        const string ordinary="欢迎使用.txt",empty="项目资料/空文件.txt",sibling="旅行手记/海岸日记.txt";
        var original=File.ReadAllBytes(Path.Combine(root,"sample","Demo.apfs"));
        Require(Convert.ToHexStringLower(SHA256.HashData(original))==
            "38cc626f9ba930c3f5609b228ae6dccd7edbf317608b65c00aa0d863ce8aa679","pinned synthetic inode sample");
        using var baseline=new BufferSource(original);
        var clean=Open(baseline);
        Require(!clean.NeedsAttention && baseline.DataReads==0,"healthy demo metadata only");
        var hashes=new[]{embedded,external,ordinary,empty,sibling}.ToDictionary(path=>path,path=>clean.ComputeHash(clean.Find(path)!));
        ulong Size(string path)=>checked((ulong)clean.Find(path)!.Length);

        // Locate the actual inode slots in the pinned synthetic leaves. All
        // mutations and metadata checksum updates are on private memory copies.
        var slots=new Dictionary<ulong,int>();
        for(int block=29;block<42;block++)
        {
            var page=original.AsMemory(block*4096,4096);
            if(ReadUInt32LittleEndian(page.Span[28..])!=14)continue;
            var tree=new TreePage(page,block,false,false);
            for(int i=0;i<tree.Count;i++)
            {
                ulong key=ReadUInt64LittleEndian(tree.Key(i));
                if(key>>60!=3)continue;
                Require(page.Span.Overlaps(tree.Value(i),out int within) && tree.Value(i).Length>=92,"inode in test leaf");
                slots.Add(key^(3UL<<60),block*4096+within);
            }
        }
        int checks=0;
        void Check(string path,bool flagged,ulong field,bool allowed,bool offline=false,bool deferred=false)
        {
            var bytes=(byte[])original.Clone();
            var id=clean.Find(path)!.ObjectId;
            int at=slots[id];
            var inode=bytes.AsSpan(at,92);
            ulong flags=ReadUInt64LittleEndian(inode[48..]);
            WriteUInt64LittleEndian(inode[48..],flagged?flags|hasSize:flags&~hasSize);
            WriteUInt64LittleEndian(inode[84..],field);
            if(offline)WriteUInt32LittleEndian(inode[68..],ReadUInt32LittleEndian(inode[68..])|0x40000000);
            FixtureChecksum(bytes.AsSpan(at/4096*4096,4096));
            using var source=new BufferSource(bytes);
            var tree=Open(source);
            var file=tree.Find(path)!;
            var label=$"{path} marked={flagged} field={field:x} offline={offline}";
            Require(file.ObjectId==id && file.Kind==EntryKind.File && source.DataReads==0,"no payload at enumeration "+label);
            if(deferred)
            {
                var output=new byte[]{0x5a};
                Reject<InvalidDataException>(()=>tree.Read(file,0,output),"external header checked on demand");
                Require(output[0]==0x5a && source.DataReads>0,"no bytes published from a mismatched external header");
            }
            else if(allowed)
                Require(file.Readable && !tree.NeedsAttention && file.Length==(long)Size(path) &&
                    tree.ComputeHash(file)==hashes[path],"legitimate bytes retained "+label);
            else
            {
                Require(!file.Readable && file.Problem!=null && tree.NeedsAttention,"unsafe size refused "+label);
                ClaimDenied(tree,file);
                Require(source.DataReads==0,"no payload from blocked stream "+label);
            }
            Require(!tree.Faulted && tree.ComputeHash(tree.Find(sibling)!)==hashes[sibling],"unrelated data intact "+label);
            checks++;
        }
        foreach(var padding in new ulong[]{0,1,ulong.MaxValue})
        {
            Check(ordinary,false,padding,true);
            Check(empty,false,padding,true);
            Check(embedded,false,padding,true);
        }
        Check(empty,true,0,true);
        Check(empty,true,1,false);
        foreach(var path in new[]{embedded,external})
        {
            Check(path,true,Size(path),true);
            Check(path,true,Size(path),false,offline:true);
            foreach(ulong invalid in new ulong[]{0,1UL<<63,ulong.MaxValue})
                Check(path,true,invalid,false);
        }
        Check(embedded,true,Size(embedded)+1,false);
        Check(external,false,Size(external),false);
        Check(external,false,0,false);
        Check(external,true,65537,false);
        Check(external,true,Size(external)+1,false,deferred:true);
        Console.WriteLine($"PASS  {checks} synthetic inode size cases, padding, contradictory declarations and lazy external headers");
    }
}

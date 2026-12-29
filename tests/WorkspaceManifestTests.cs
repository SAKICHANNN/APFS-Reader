using System.Buffers.Binary;
using System.Security.Cryptography;
using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceManifestTests(string root)
    {
        const int max=16*1024*1024;
        const ulong added=1UL<<63;
        var empty=new WorkspaceManifest(added,[],[]);
        WorkspaceContent Content(ulong key,WorkspaceData? data=null)=>new(key,0x20,1,ulong.MaxValue,3,4,data);
        WorkspaceName Item(ulong key,string name="a")=>new(key,1,name,false,false);
        void Fail(WorkspaceManifest m)=>Reject<InvalidDataException>(()=>m.Encode(),"invalid manifest not encoded");
        void Bad(byte[] raw)=>Reject<InvalidDataException>(()=>WorkspaceManifest.Decode(raw),"invalid manifest not decoded");
        void Resign(byte[] raw)
        {
            SHA256.HashData(raw.AsSpan(0,raw.Length-32),raw.AsSpan(^32));
            Bad(raw);
        }
        void Change(byte[] input,int pos,long value,int size=8)
        {
            var raw=(byte[])input.Clone();
            if(size==1)raw[pos]=(byte)value;
            else if(size==2)BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(pos),(ushort)value);
            else if(size==4)BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(pos),(int)value);
            else BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(pos),value);
            Resign(raw);
        }

        var blank=empty.Encode();
        Require(Convert.ToHexString(blank)=="415046534D414E3100000000000000800000000000000000"+
            "2AA1ECE51FBCCDA21EA74E8C48ACF89619518C2B80D3C3209658B038AC9B53BE","stable v1 empty encoding");
        Require(WorkspaceManifest.Decode(blank) is {NextKey:added,Names:[],Contents:[]},"empty decode");
        foreach(string name in new[]{"",".","..","/","x\\y","n:ads","x*","x\"y","a?","a<",">","a|","foo ","foo.",
            "AUX","prn.txt","NUL.con","CONIN$","lpt¹.log","com0","COM9 .txt","a\0","a\u202e","a\u2067",
            "\u007f","\uFEFF","\ud800","\udfff",new string('x',256),new string('x',254)+"🌍"})
        {
            Require(!WorkspaceManifest.ValidName(name),"invalid name rejected");
            Fail(empty with{Names=[Item(2,name)]});
        }
        foreach(string name in new[]{"文档 1","e\u0301","é","a.b","👩‍🚀",".hidden",new string('页',255),new string('x',253)+"🌍"})
        {
            Require(WorkspaceManifest.ValidName(name),"ordinary name accepted");
            var packed=(empty with{Names=[Item(2,name)]}).Encode();
            Require(WorkspaceManifest.Decode(packed).Names[0].Name==name,"exact spelling preserved");
        }

        var first=new WorkspaceChunk(4096,65536,new string('a',64));
        var tail=new WorkspaceChunk(18*4096,7,new string('B',64));
        var pages=new WorkspaceData(131072,0,new(){{1,tail},{0,first}});
        var tomb=new WorkspaceName(5,0,"",false,true);
        var dir=new WorkspaceName(added,1,"相册",true,false);
        var child=new WorkspaceName(added+1,added,"🌍.raw",false,false);
        var sample=new WorkspaceManifest(added+3,[child,tomb,dir,Item(2)],
            [Content(added+1,pages),Content(added),Content(5,WorkspaceData.Original(16)),Content(1)]);
        byte[] canonical=sample.Encode();
        // Independent packed vectors include Unicode names, a directory,
        // tombstone, inherited file, mixed integer widths and a page table
        // on either side of the v1/v2 boundary. Check the reusable buffer
        // separately, including the bytes just outside its active span.
        foreach(var (count,digest) in new[]{
            (2,"3c759fd5d3ef08d250f03bea1a5e07d6aacf02b8fcb82c7dcebd872f6d147a1f"),
            (65536,"375478443c852c3923cce53c76966b7ec9ac005a964ba89f2f9499332ebefbbc"),
            (65537,"7eb053a277afef4e18b8d826b622aebc25e77e5b58b324702a865a685163ba7d")})
        {
            var blocks=pages.Blocks;
            for(int i=2;i<count;i++)blocks.Add(i,tail with{Offset=(17L+i)*4096});
            var rows=(WorkspaceContent[])sample.Contents.Clone();
            rows[0]=rows[0] with{Data=new WorkspaceData(65536L*count,0,blocks)};
            var vector=sample with{Contents=rows};
            byte[] packed=vector.Encode();
            Require(Convert.ToHexStringLower(SHA256.HashData(packed))==digest,"mixed manifest vector "+count);
            var buffer=new byte[packed.Length+4096];
            Array.Fill(buffer,(byte)0xaf);
            for(int pass=0;pass<2;pass++)
            {
                var hash=vector.EncodeForCommit(buffer,packed.Length);
                Require(buffer.AsSpan(0,packed.Length).SequenceEqual(packed) &&
                    !buffer.AsSpan(packed.Length).ContainsAnyExcept((byte)0xaf) &&
                    (count==2?hash==null:hash!=null && Convert.ToHexStringLower(hash)==digest),
                    "exact commit encoding and digest "+count);
                buffer.AsSpan(0,packed.Length).Fill(0x74);
            }
        }
        Require(sample.Names[0]==child && sample.Contents[0].Key==added+1,"input order unchanged");
        var shuffled=sample with{Names=sample.Names.Reverse().ToArray(),Contents=sample.Contents.Reverse().ToArray()};
        Require(canonical.AsSpan().SequenceEqual(shuffled.Encode()),"deterministic unique key order");
        var decoded=WorkspaceManifest.Decode(canonical);
        Require(decoded.Names.SequenceEqual(sample.Names.OrderBy(v=>v.Key)) && decoded.NextKey==added+3 &&
            decoded.Contents[0]==Content(1) && decoded.Contents[1].Data?.SourceLimit==16 &&
            decoded.Contents[^1].Data!.Blocks[0]==first with{Sha256=first.Sha256.ToUpperInvariant()} &&
            decoded.Contents[^1].Data!.Blocks[1]==tail && decoded.Encode().AsSpan().SequenceEqual(canonical),
            "complete binary round trip");
        var ordered=decoded.Contents;
        for(int index=0;index<ordered.Length;index++)
        {
            var mixed=ordered.Skip(1).ToList();
            mixed.Insert(index,ordered[0]);
            var candidate=sample with{Contents=mixed.ToArray()};
            Require(candidate.Encode().AsSpan().SequenceEqual(canonical) &&
                candidate.Contents.SequenceEqual(mixed),"root position "+index);
            mixed.Insert(index+1,ordered[0]);
            Fail(sample with{Contents=mixed.ToArray()});
        }
        var descending=sample with{Contents=[ordered[3],ordered[0],ordered[2],ordered[1]]};
        Require(descending.Encode().AsSpan().SequenceEqual(canonical),"unsorted keys following the root");
        Fail(sample with{Contents=[ordered[1],ordered[0],ordered[2],ordered[0],ordered[3]]});
        Fail(empty with{NextKey=added-1});
        Fail(empty with{Names=[Item(1)]});
        Fail(empty with{Names=[Item(0)]});
        Fail(empty with{Names=[Item(3),Item(3)]});
        Fail(empty with{Names=[Item(2) with{Parent=0}]});
        Fail(empty with{Names=[Item(2) with{Parent=added}]});
        Fail(empty with{Names=[tomb with{Parent=1}]});
        Fail(empty with{Names=[tomb with{Name="x"}]});
        Fail(sample with{Names=[tomb with{Key=added}]});
        Fail(empty with{Contents=[Content(0)]});
        Fail(empty with{Contents=[Content(1,pages)]});
        Fail(empty with{Contents=[Content(2),Content(2)]});
        Fail(empty with{Names=[Item(2)],Contents=[Content(2)]});
        Fail(empty with{Contents=[Content(2,pages),Content(3,pages)]});
        Fail(empty with{NextKey=added+1,Names=[dir]});
        Fail(empty with{NextKey=added+1,Contents=[Content(added)]});
        Fail(empty with{NextKey=added+1,Names=[Item(added)],Contents=[Content(added,WorkspaceData.Original(10))]});
        Fail(empty with{Contents=[null!]});
        Fail(empty with{Names=null!});
        Bad(null!);
        Bad([]);
        Bad(new byte[max+1]);
        for(int i=0;i<canonical.Length;i++)
        {
            var changed=(byte[])canonical.Clone();
            changed[i]^=1;
            Bad(changed);
        }
        // 重新签摘要后仍须拒绝截断、尾随字节、计数炸弹与不规范字段。
        for(int n=24;n<canonical.Length-32;n++)
        {
            byte[] cut=new byte[n+32];
            canonical.AsSpan(0,n).CopyTo(cut);
            Resign(cut);
        }
        Resign([..canonical,0]);
        Change(blank,0,0);
        Change(blank,8,1);
        foreach(int count in new[]{-1,int.MinValue,int.MaxValue,1})
        {
            Change(blank,16,count,4);
            Change(blank,20,count,4);
        }
        var names=(empty with{Names=[Item(3),Item(7)]}).Encode();
        Change(names,24,1);
        Change(names,32,0);
        Change(names,40,4,1);
        Change(names,41,65535,2);
        Change(names,43,0xff,1);
        Change(names,43,'/',1);
        Change(names,44,2);
        Change(names,44,3);
        var dirs=(empty with{Contents=[Content(3),Content(7)]}).Encode();
        Change(dirs,69,3);
        Change(dirs,69,2);
        var file=(empty with{Contents=[Content(3,pages)]}).Encode();
        Require(file.Length==56+45+20+52*2,"compact block references");
        Change(file,68,2,1);
        Change(file,69,-1);
        Change(file,77,200000);
        foreach(int n in new[]{-1,0,1,3,65537,int.MaxValue})Change(file,85,n,4);
        Change(file,89,-1);
        Change(file,97,0);
        Change(file,97,4097);
        Change(file,105,65537,4);
        Change(file,141,0);
        Change(file,141,long.MaxValue);
        Change(file,149,4096);
        Change(file,149,8192);
        Change(file,157,0,4);

        // 21399 张 784 字节的名称记录，加一张 344 字节的记录和 56 字节外壳。
        var boundary=new WorkspaceName[21400];
        string prefix=new('页',253);
        for(int i=0;i<boundary.Length-1;i++)
            boundary[i]=Item((ulong)i+2,prefix+(char)(0x4e00+i/256)+(char)(0x4e00+i%256));
        boundary[^1]=Item(50000,new string('界',108)+"x");
        var full=empty with{Names=boundary};
        byte[] exact=full.Encode();
        Require(exact.Length==max && WorkspaceManifest.Decode(exact).Names[^1]==boundary[^1],"16 MiB inclusive");
        boundary[^1]=boundary[^1] with{Name=boundary[^1].Name+"x"};
        Fail(full);
        Console.WriteLine("PASS workspace manifest: canonical binary format, strict counts, names, blocks and 16 MiB ceiling");
    }
}

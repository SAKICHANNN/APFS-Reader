using Apfs.Mount;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Apfs.Tests;

internal static partial class Suite
{
    internal static void WorkspaceDataTests(string root)
    {
        const int page=65536;
        string dir=Directory.CreateDirectory(Path.Combine(root,"data-"+Guid.NewGuid().ToString("N"))).FullName;
        WorkspaceLog Log(string name,bool create=true)=>new(
            new FileStream(Path.Combine(dir,name),create?FileMode.CreateNew:FileMode.Open,FileAccess.ReadWrite,FileShare.None),
            new string('a',64),create);
        var json=new JsonSerializerOptions
        {
            AllowDuplicateProperties=false,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters=true,RespectNullableAnnotations=true,PropertyNamingPolicy=JsonNamingPolicy.CamelCase
        };
        byte[] Encode(WorkspaceData data)=>JsonSerializer.SerializeToUtf8Bytes(data,json);
        WorkspaceData Decode(byte[] raw)=>JsonSerializer.Deserialize<WorkspaceData>(raw,json)!;
        var rng=new Random(342107);
        byte[] raw=new byte[2*page+17];
        rng.NextBytes(raw);
        var baseline=WorkspaceData.Original(raw.Length);
        void Source(long offset,Span<byte> dest)=>raw.AsSpan((int)offset,dest.Length).CopyTo(dest);
        void Exact(WorkspaceLog log,WorkspaceData file,byte[] expected,WorkspaceBaseRead? source)
        {
            file.Validate(raw.Length);
            var got=new byte[expected.Length+5];
            got.AsSpan().Fill(19);
            Require(file.Length==expected.Length && file.Read(log,source,0,got)==expected.Length &&
                got.AsSpan(0,expected.Length).SequenceEqual(expected) && !got.AsSpan(expected.Length).ContainsAnyExcept((byte)19),
                "workspace complete bytes and EOF");
        }

        using(var log=Log("unit"))
        {
            Require(baseline.Read(log,null,raw.Length,stackalloc byte[6])==0,"EOF without source");
            Reject<IOException>(()=>baseline.Read(log,null,0,new byte[1]),"missing source never becomes zero");
            Reject<IOException>(()=>baseline.Write(log,null,0,[4]),"missing preserved bytes");
            Require(ReferenceEquals(baseline,baseline.Write(log,null,long.MaxValue,[])),"zero write");
            Reject<ArgumentOutOfRangeException>(()=>baseline.Read(log,null,-1,new byte[1]),"negative read");
            Reject<ArgumentOutOfRangeException>(()=>baseline.Write(log,null,long.MaxValue,[1]),"overflowing write");
            Reject<ArgumentOutOfRangeException>(()=>baseline.Resize(log,null,-1),"negative resize");

            var calls=new List<(long,int)>();
            void Trace(long at,Span<byte> dest){calls.Add((at,dest.Length));Source(at,dest);}
            var a=baseline.Write(log,Trace,2,[7,8,9]);
            Require(calls.SequenceEqual([(0L,2),(5L,page-5)]),"preserve only uncovered source");
            var b=a.Write(log,null,1,[5]);
            var c=b.Write(log,null,page,new byte[page+17]);
            byte[] expected=new byte[raw.Length];
            raw.AsSpan(0,page).CopyTo(expected);
            new byte[]{5,7,8,9}.CopyTo(expected,1);
            Exact(log,c,expected,null);
            Exact(log,baseline,raw,Source);
            var held=c.Blocks;
            var copy=new WorkspaceData(c.Length,c.SourceLimit,held);
            held.Clear();
            copy.Blocks.Clear();
            Require(copy.BlockCount==3 && c.BlockCount==3,"immutable page maps");
            Exact(log,Decode(Encode(copy)),expected,null);

            var shrunk=c.Resize(log,null,3).Resize(log,null,raw.Length);
            Exact(log,shrunk,[..expected[..3],..new byte[raw.Length-3]],null);
            var shortBase=baseline.Resize(log,null,1).Resize(log,null,20);
            Exact(log,shortBase,[raw[0],..new byte[19]],Source);
            var cleared=c.Resize(log,null,0).Resize(log,null,raw.Length);
            Exact(log,cleared,new byte[raw.Length],null);
            var holes=cleared.Write(log,null,page+7,[77]).Write(log,null,page+13,[88]);
            byte[] zeros=new byte[raw.Length];
            zeros[page+7]=77;
            zeros[page+13]=88;
            Exact(log,holes,zeros,null);
            Exact(log,c,expected,null);

            var huge=WorkspaceData.Original(0).Write(log,null,long.MaxValue-1,[89]);
            huge.Validate(0);
            byte[] tail=new byte[4];
            Require(huge.BlockCount==1 && huge.Length==long.MaxValue &&
                huge.Read(log,null,long.MaxValue-3,tail)==3 && tail is [0,0,89,0],"sparse signed limit");
            Require(huge.Resize(log,null,page).BlockCount==0,"discard sparse tail");

            WorkspaceChunk block=c.Blocks[0];
            void Bad(long length,long limit,long key,WorkspaceChunk chunk)=>
                Reject<InvalidDataException>(()=>new WorkspaceData(length,limit,new(){{key,chunk}}).Validate(raw.Length),"bad file map");
            Bad(-1,0,0,block);
            Bad(page,page+1,0,block);
            Bad(4*page,raw.Length+1,0,block);
            Bad(page,-1,0,block);
            Bad(page,0,-1,block);
            Bad(page,0,long.MaxValue,block);
            Bad(page,0,1,block);
            Bad(page-1,0,0,block);
            Bad(page,page,0,block with{Length=page-1});
            Bad(page,0,0,block with{Length=0});
            Bad(2*page,0,0,block with{Length=page+1});
            Bad(page,0,0,block with{Offset=0});
            Bad(page,0,0,block with{Offset=4097});
            Bad(page,0,0,block with{Offset=long.MaxValue-4095});
            Bad(page,0,0,block with{Sha256=new string('G',64)});
            Reject<JsonException>(()=>Decode("{\"length\":0,\"blocks\":{}}"u8.ToArray()),"required source limit");

            log.Commit(Encode(c));
            void Fail(long at,Span<byte> data)
            {
                if(at>=page)throw new IOException("模拟源读取失败");
                Source(at,data);
            }
            Reject<IOException>(()=>baseline.Write(log,Fail,page-1,[1,2]),"write failure after earlier append");
            byte[] pair=new byte[2];
            Require(baseline.Read(log,Source,page-1,pair)==2 && pair.AsSpan().SequenceEqual(raw.AsSpan(page-1,2)),
                "contiguous source across page boundary");
            var mixed=new WorkspaceData(raw.Length,raw.Length,new(){{1,c.Blocks[1]}});
            var failed=new byte[page+2];
            calls.Clear();
            Require(mixed.Read(log,Trace,page-1,failed)==failed.Length && calls.SequenceEqual([(page-1L,1),(2L*page,1)]) &&
                failed[0]==raw[page-1] && !failed.AsSpan(1,page).ContainsAnyExcept((byte)0) && failed[^1]==raw[2*page],
                "local page separates inherited source ranges");
            failed.AsSpan().Fill(19);
            Reject<IOException>(()=>mixed.Read(log,Fail,page-1,failed),"partial source failure");
            Require(!failed.AsSpan().ContainsAnyExcept((byte)0) && log.Generation==1,"failed read does not expose partial data");
            Exact(log,Decode(log.Metadata!),expected,null);
        }
        using(var log=Log("unit",false))
        {
            var committed=Decode(log.Metadata!);
            Require(log.RecoveredTailBytes>0 && committed.BlockCount==3,"failed writes only leave uncommitted tail");
            committed.Validate(raw.Length);
            var first=new byte[2];
            Require(committed.Read(log,null,1,first)==2 && first is [5,7],"older commit intact");
        }
        var damaged=File.ReadAllBytes(Path.Combine(dir,"unit"));
        int atBlock;
        using(var log=Log("unit",false))atBlock=(int)Decode(log.Metadata!).Blocks[0].Offset;
        damaged[atBlock+53]^=1;
        using(var f=new FileStream(Path.Combine(dir,"damaged"),FileMode.CreateNew,FileAccess.Write))f.Write(damaged);
        using(var log=Log("damaged",false))
        {
            var committed=Decode(log.Metadata!);
            Reject<InvalidDataException>(()=>committed.Read(log,Source,0,new byte[1]),"whole digest checked on partial read");
            Reject<IOException>(()=>committed.Write(log,null,0,new byte[page]),"damaged log remains locked");
        }
        using(var log=Log("damaged",false))
        {
            var committed=Decode(log.Metadata!);
            Reject<InvalidDataException>(()=>committed.Write(log,Source,0,[1]),"preserved block corruption");
        }
        using(var log=Log("damaged",false))
        {
            var committed=Decode(log.Metadata!);
            Reject<InvalidDataException>(()=>committed.Resize(log,null,1),"truncated block corruption");
        }

        // 反复和普通内存文件对照，并从严格 JSON 持久化结果继续操作。
        byte[] model=(byte[])raw.Clone();
        using(var log=Log("random"))
        {
            var file=baseline;
            for(int i=0;i<192;i++)
            {
                WorkspaceData before=file;
                byte[] prior=(byte[])model.Clone();
                if(rng.Next(4)==0)
                {
                    int size=rng.Next(4*page+1);
                    file=file.Resize(log,null,size);
                    Array.Resize(ref model,size);
                }
                else
                {
                    int start=rng.Next(4*page),n=rng.Next(2*page+1);
                    byte[] write=new byte[n];
                    rng.NextBytes(write);
                    file=file.Write(log,Source,start,write);
                    if(n>0 && start+n>model.Length)Array.Resize(ref model,start+n);
                    if(n>0)write.CopyTo(model,start);
                }
                if(i%13==0)file=Decode(Encode(file));
                Exact(log,file,model,Source);
                Exact(log,before,prior,Source);
                int at=rng.Next(model.Length+8);
                int count=rng.Next(page+5);
                byte[] part=new byte[count];
                int actual=file.Read(log,Source,at,part);
                Require(actual==Math.Clamp(model.Length-at,0,count) &&
                    (actual==0 || part.AsSpan(0,actual).SequenceEqual(model.AsSpan(at,actual))),"random read");
            }
            log.Commit(Encode(file));
        }
        using(var log=Log("random",false))Exact(log,Decode(log.Metadata!),model,Source);

        using(var log=Log("budget"))
        {
            var refs=new SortedDictionary<long,WorkspaceChunk>();
            WorkspaceChunk one=log.Append([1]);
            const int capacity=WorkspaceData.MaxBlocks;
            for(int i=0;i<capacity;i++)refs.Add(i,one);
            var full=new WorkspaceData((long)capacity*page,0,refs);
            full.Validate(0);
            Require(full.Write(log,null,0,[2]).BlockCount==capacity,"replacement at block budget");
            Reject<IOException>(()=>full.Write(log,null,full.Length,[1]),"new page over budget");
            refs.Add(capacity,one);
            Reject<InvalidDataException>(()=>new WorkspaceData(full.Length+1,0,refs),"oversized JSON index");
        }
        Console.WriteLine("PASS local workspace data: immutable sparse writes, resize, JSON, faults and limits");
    }
}

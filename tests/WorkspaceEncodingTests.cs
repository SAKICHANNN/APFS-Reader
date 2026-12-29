using Apfs.Mount;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void CheckRowCopies()
    {
        const ulong first=WorkspaceTree.FirstNew;
        foreach(int count in new[]{1023,1024,1025,4097,32768})
        {
            var names=Enumerable.Range(0,count).Select(i=>new WorkspaceName(
                first+(ulong)i,1,$"photo-{i:D5}.jpg",false,false)).ToArray();
            var files=names.Select(n=>new WorkspaceContent(n.Key,32,1,2,3,4,WorkspaceData.Original(0))).ToList();
            files.Insert(count/2,new(1,16,4,3,2,1,null));
            var rows=files.ToArray();
            var manifest=new WorkspaceManifest(first+(ulong)count,names,rows);
            var expected=manifest.Encode();
            byte[] digest=SHA256.HashData(expected);
            void Compare()
            {
                byte[] output=new byte[expected.Length+1];
                output[^1]=151;
                var actual=manifest.EncodeForCommit(output,expected.Length);
                if(output[^1]!=151 || !expected.AsSpan().SequenceEqual(output.AsSpan(0,expected.Length)) ||
                    !digest.AsSpan().SequenceEqual(actual))throw new InvalidDataException("Commit encoding differs.");
            }
            Compare();
            Array.Reverse(names);
            Array.Reverse(rows);
            var oldNames=names.ToArray();
            var oldRows=rows.ToArray();
            byte[] buffer=new byte[expected.Length];
            void Refuse()=>Reject<InvalidDataException>(()=>manifest.EncodeForCommit(buffer,expected.Length),
                "invalid row during commit");
            names[^1]=null!;
            Refuse();
            names[^1]=oldNames[^1];
            rows[^1]=rows[0];
            Refuse();
            rows[^1]=oldRows[^1];
            Parallel.For(0,4,new ParallelOptions{MaxDegreeOfParallelism=2},_=>Compare());
            Require(names.SequenceEqual(oldNames) && rows.SequenceEqual(oldRows),"sort only private rows");
        }
    }

    public static void WorkspaceEncodingTests(string root)
    {
        const int page=65536;
        const ulong first=1UL<<63;
        static WorkspaceContent File(ulong key,WorkspaceData data)=>new(key,32,1,2,3,4,data);
        static WorkspaceManifest Single(WorkspaceData data)=>new(first,[],[File(2,data)]);
        static WorkspaceData One(WorkspaceChunk block)=>new(page,0,new(){{0,block}});
        static void Fail(WorkspaceManifest item,string reason)=>
            Reject<InvalidDataException>(()=>item.Encode(),"invalid encoding "+reason);
        static void RejectOffset(byte[] source,int at,long offset)
        {
            var corrupt=(byte[])source.Clone();
            BinaryPrimitives.WriteInt64LittleEndian(corrupt.AsSpan(at),offset);
            SHA256.HashData(corrupt.AsSpan(0,corrupt.Length-32),corrupt.AsSpan(^32));
            Reject<InvalidDataException>(()=>WorkspaceManifest.Decode(corrupt),"re-signed overlapping ranges");
        }

        // Independent v1 fixtures (little-endian packed fields, SHA-256 over
        // the payload, then SHA-256 over the whole envelope). Logical indices
        // are a permutation of contiguous physical records of 1, 1, 2 or 17 pages.
        Span<byte> seed=stackalloc byte[4];
        foreach(var (count,digest) in new[]{
            (128,"05d6c43ec0bfcd6747816d6677ca61cc11fa09ac898496cfe6277cf6dceb80be"),
            (129,"1d4be122134d21b1ea390880ad75385e5aba0010a3c255f49e73118172f8631e"),
            (1024,"98a0d383205d9b109c07bdd230c0d50059bd73248629977e057e2f02cefa1fb3")})
        {
            int[] sizes=[1,4036,4037,65536];
            var input=new SortedDictionary<long,WorkspaceChunk>();
            long offset=4096;
            for(int i=0;i<count;i++)
            {
                int index=i*37%count,n=sizes[i%4];
                BinaryPrimitives.WriteInt32LittleEndian(seed,index);
                string hex=Convert.ToHexString(SHA256.HashData(seed));
                input.Add(index,new(offset,n,i%2==0?hex:hex.ToLowerInvariant()));
                offset+=(n+36+4071)/4072*4096L;
            }
            var data=new WorkspaceData((long)count*page,0,input);
            var m=Single(data);
            var bytes=m.Encode();
            Require(Convert.ToHexStringLower(SHA256.HashData(bytes))==digest &&
                WorkspaceManifest.Decode(bytes).Encode().AsSpan().SequenceEqual(bytes),"v1 vector "+count);
            input.Clear();
            data.Blocks.Clear();
            Require(data.BlockCount==count && m.Encode().AsSpan().SequenceEqual(bytes),"frozen page table");
            const int firstOffset=24+45+20+8;
            RejectOffset(bytes,firstOffset+52*37,4096);
            var copied=data.Blocks;
            copied[37]=copied[37] with{Offset=4096};
            Fail(Single(new(data.Length,0,copied)),"interleaved duplicate");
            copied[37]=copied[37] with{Offset=8192};
            copied[count-1]=copied[count-1] with{Sha256=new string('F',63)+"g"};
            Fail(Single(new(data.Length,0,copied)),"late bad digest");
            Require(m.Encode().AsSpan().SequenceEqual(bytes),"encoding after pooled failure");
            Parallel.For(0,4,new ParallelOptions{MaxDegreeOfParallelism=2},_=>
                Require(m.Encode().AsSpan().SequenceEqual(bytes),"concurrent immutable encoding"));
        }

        var full=new WorkspaceChunk(4096,page,new string('a',64));
        var tiny=new WorkspaceChunk(18*4096,1,new string('B',64));
        WorkspaceManifest Pair(WorkspaceChunk a,WorkspaceChunk b)=>new(first,[],[File(3,One(b)),File(2,One(a))]);
        foreach(bool reverse in new[]{false,true})
        {
            var valid=reverse?Pair(tiny,full):Pair(full,tiny);
            var bytes=valid.Encode();
            Require(WorkspaceManifest.Decode(bytes).Encode().AsSpan().SequenceEqual(bytes),"touching file ranges");
            var bad=tiny with{Offset=tiny.Offset-4096};
            Fail(reverse?Pair(bad,full):Pair(full,bad),"cross-file interior");
            RejectOffset(bytes,24+45+20+8+(reverse?0:45+20+52),bad.Offset);
        }
        var last=tiny with{Offset=(long.MaxValue&~4095L)-4096};
        Require(WorkspaceManifest.Decode(Single(One(last)).Encode()).Contents.Length==1,"last full physical page");
        Fail(Single(One(last with{Offset=last.Offset+4096})),"physical end overflow");
        foreach(var invalid in new string?[]{null,"",new('0',63),new('0',65),"G"+new string('0',63),
            new string('F',63)+"\uFF11",new string('1',63)+"\0"})
        {
            var data=One(tiny with{Sha256=invalid!});
            Reject<InvalidDataException>(()=>data.Validate(0),"bad standalone digest");
            Fail(Single(data),"bad encoded digest");
        }
        CheckRowCopies();
        Console.WriteLine("PASS workspace encoding: stable v1 bytes, immutable input, shuffled ranges and digest errors");
    }
}

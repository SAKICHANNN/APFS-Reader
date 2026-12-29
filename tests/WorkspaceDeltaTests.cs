using System.Buffers.Binary;
using System.Security.Cryptography;
using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void CheckSamePositionRuns()
    {
        // Same-size inputs only allow same-offset and literal segments.
        // Check both the patch bytes and minimum budget, including the
        // boundary between a short trailing segment and a mismatched one.
        foreach(int length in new[]{1,2,255,256,257,511,512,513,4095,4096,4097,65535,65536,65537})
        {
            var source=new byte[length];
            new Random(length).NextBytes(source);
            foreach(int at in new[]{0,1,254,255,256,257,4095,4096,length-2,length-1,length})
            {
                if(at<0 || at>length)continue;
                byte[] target=(byte[])source.Clone();
                if(at<length)target[at]^=0x80;
                var expected=new List<byte>();
                void Same(int count)
                {
                    if(count==0)return;
                    int last=(count-1)/256;
                    expected.AddRange([1,(byte)last,(byte)(last>>8)]);
                }
                if(at==length)Same(length);
                else
                {
                    int start=at-at%256;
                    Same(start);
                    int n=Math.Min(256,length-start);
                    expected.AddRange([0,0,0]);
                    expected.AddRange(target[start..(start+n)]);
                    Same(length-start-n);
                }
                byte[]? classic=WorkspaceDelta.Encode(source,target,expected.Count);
                byte[]? local=WorkspaceDelta.EncodeLocal(source,target,expected.Count,out bool extended);
                Require(classic!=null && local!=null && !extended && expected.SequenceEqual(classic) &&
                    expected.SequenceEqual(local) && WorkspaceDelta.Decode(source,local,length).AsSpan().SequenceEqual(target),
                    "same-position run at "+at+" of "+length);
                Require(WorkspaceDelta.EncodeLocal(source,target,expected.Count-1,out bool upgrade)==null && !upgrade,
                    "tight same-position budget");
            }
        }
    }

    public static void WorkspaceDeltaTests(string root)
    {
        const int page=4096,body=page-24,digestAt=page-40;
        string id=new('a',64);
        string dir=Directory.CreateDirectory(Path.Combine(root,"delta-"+Guid.NewGuid().ToString("N"))).FullName;
        string Sample(string name,ReadOnlySpan<byte> data)
        {
            string path=Path.Combine(dir,name);
            using var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            f.Write(data);
            return path;
        }
        WorkspaceLog Open(string file)=>new(new WorkspaceFile(file),id,true);
        void Damaged(string name,byte[] bytes)
        {
            string path=Sample(name,bytes);
            Reject<InvalidDataException>(()=>Open(path),name);
            Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes),"no rollback or repair "+name);
        }
        static void Sign(Span<byte> seal)=>SHA256.HashData(seal[..digestAt],seal[digestAt..^8]);
        static int Physical(int n)=>(n+body-1)/body*page;

        var random=new Random(426);
        byte[] original=new byte[10537];
        random.NextBytes(original);
        byte[] next=(byte[])original.Clone();
        next[7]++;
        string main=Sample("mixed",[]);
        using(var log=Open(main))log.Commit(original);
        byte[] first=File.ReadAllBytes(main);
        using(var log=Open(main))
        {
            log.Metadata![1]++;
            log.Commit(next);
        }
        byte[] both=File.ReadAllBytes(main);
        Require(first.AsSpan(^8).SequenceEqual("COMMIT01"u8) && both.AsSpan(^8).SequenceEqual("COMMIT02"u8) &&
            both.Length==first.Length+2*page && both.AsSpan(first.Length,8).SequenceEqual("DELTA001"u8) &&
            both.AsSpan(0,first.Length).SequenceEqual(first),"distinct delta payload and seal, intact v1 prefix");
        using(var log=Open(main))
            Require(log.Generation==2 && log.Metadata!.AsSpan().SequenceEqual(next),"immutable checkpoint");

        foreach(int n in new[]{1,8,page-1,page,page+1,page+8,2*page-40,2*page-1})
        {
            var prefix=both[..(first.Length+n)];
            string cut=Sample("cut-"+n,prefix);
            using(var log=Open(cut))
            {
                Require(log.Generation==1 && log.RecoveredTailBytes==n &&
                    log.Metadata!.AsSpan().SequenceEqual(original),"visible interrupted delta "+n);
                log.Commit(next);
            }
            Require(File.ReadAllBytes(cut).AsSpan(0,prefix.Length).SequenceEqual(prefix),"retained interrupted tail "+n);
            using var reopened=Open(cut);
            Require(reopened.Generation==2 && reopened.RecoveredTailBytes==0 &&
                reopened.Metadata!.AsSpan().SequenceEqual(next),"resumed delta "+n);
        }
        foreach(int phase in new[]{1,2})
        {
            string path=Sample("flush-"+phase,first);
            using(var f=new WorkspaceFile(path))
            using(var log=new WorkspaceLog(f,id,false))
            {
                f.FailingFlush=phase;
                Reject<IOException>(()=>log.Commit(next),"delta durability barrier");
                Require(log.Faulted && log.Generation==1 && log.Metadata!.AsSpan().SequenceEqual(original),
                    "failed delta not acknowledged");
                Reject<IOException>(()=>log.Commit(next),"failed delta freezes log");
            }
            using var reopened=Open(path);
            Require(reopened.Generation==phase && reopened.Metadata!.AsSpan().SequenceEqual(phase==1?original:next),
                "resume only complete delta seal");
        }
        foreach(int pos in new[]{page+16,first.Length-40,first.Length,first.Length+19,both.Length-page,both.Length-1})
        {
            var damaged=(byte[])both.Clone();
            damaged[pos]^=1;
            Damaged("corrupt-"+pos,damaged);
        }
        foreach(int field in new[]{64,68,100,108,112,144})
        {
            var damaged=(byte[])both.Clone();
            var seal=damaged.AsSpan(^page);
            seal[field]^=1;
            Sign(seal);
            Damaged("resigned-"+field,damaged);
        }
        foreach(byte kind in new byte[]{0,3})
        {
            var damaged=(byte[])both.Clone();
            var seal=damaged.AsSpan(^page);
            var patch=damaged.AsSpan(first.Length+16,BinaryPrimitives.ReadInt32LittleEndian(seal[64..]));
            if(kind==0)patch[3]^=1; // 原文被改、负载摘要正常，还原后的摘要必须拦截。
            else patch[0]=kind;
            SHA256.HashData(patch,seal[68..100]);
            Sign(seal);
            Damaged("resigned-payload-"+kind,damaged);
        }

        // 跨越内部 16 页读写缓冲区，覆盖续页中断、错位和完整恢复。
        byte[] large=new byte[160000];
        random.NextBytes(large);
        byte[] modified=(byte[])large.Clone();
        random.NextBytes(modified.AsSpan(921,70000));
        string multi=Sample("multi",[]);
        long boundary;
        using(var log=Open(multi))
        {
            log.Commit(large);
            boundary=log.FileBytes;
            log.Commit(modified);
        }
        byte[] multiBytes=File.ReadAllBytes(multi);
        int continuation=checked((int)boundary+16*page);
        Require(multiBytes.AsSpan(continuation,8).SequenceEqual("MORE0001"u8) &&
            multiBytes.AsSpan(^8).SequenceEqual("COMMIT02"u8),"multiple physical delta buffers");
        using(var log=Open(multi))
            Require(log.Metadata!.AsSpan().SequenceEqual(modified),"multi-page delta restore");
        string incomplete=Sample("mid-continuation",multiBytes.AsSpan(0,continuation+321));
        using(var log=Open(incomplete))
        {
            Require(log.Generation==1 && log.RecoveredTailBytes==16*page+321 &&
                log.Metadata!.AsSpan().SequenceEqual(large),"partial delta in continuation page");
            log.Commit(modified);
        }
        using(var log=Open(incomplete))
            Require(log.Metadata!.AsSpan().SequenceEqual(modified),"resume multi-page delta");
        multiBytes[continuation+8]^=1;
        Damaged("misplaced-delta-page",multiBytes);

        // 确认续写时继承上次运行的差量计数，已达上限必须产生检查点。
        using(var log=Open(main))
            for(int i=1;i<WorkspaceDelta.MaxRun;i++)log.Commit(next);
        var chain=File.ReadAllBytes(main);
        Require(chain.AsSpan(^8).SequenceEqual("COMMIT02"u8) &&
            chain.Length==first.Length+2*page*WorkspaceDelta.MaxRun,"limited run of direct deltas");
        using(var log=Open(main))log.Commit(next);
        var after=File.ReadAllBytes(main);
        Require(after.AsSpan(^8).SequenceEqual("COMMIT01"u8) &&
            after.Length==chain.Length+Physical(next.Length)+page,"periodic full checkpoint across reopen");
        using(var log=Open(main))
            Require(log.Generation==WorkspaceDelta.MaxRun+2 && log.Metadata!.AsSpan().SequenceEqual(next),
                "full checkpoint after delta run");

        // 额外拼接一条具有正确物理位置、代号和摘要的差量，必须被连续次数限制拒绝。
        byte[] excess=[..chain,..chain.AsSpan(^(2*page))];
        BinaryPrimitives.WriteInt64LittleEndian(excess.AsSpan(chain.Length+8),chain.Length);
        var extra=excess.AsSpan(^page);
        BinaryPrimitives.WriteInt64LittleEndian(extra[8..],chain.Length+page);
        BinaryPrimitives.WriteInt64LittleEndian(extra[16..],WorkspaceDelta.MaxRun+2);
        BinaryPrimitives.WriteInt64LittleEndian(extra[24..],chain.Length-page);
        chain.AsSpan(^40..^8).CopyTo(extra[32..]);
        Sign(extra);
        Damaged("excess-run",excess);
        var indirect=(byte[])chain.Clone();
        var indirectSeal=indirect.AsSpan(^page);
        BinaryPrimitives.WriteInt64LittleEndian(indirectSeal[100..],chain.Length-3*page);
        Sign(indirectSeal);
        Damaged("indirect-reference",indirect);

        byte[] largest=new byte[16*1024*1024];
        byte[] same=WorkspaceDelta.Encode(largest,largest,3)!;
        Require(same is [1,255,255] && WorkspaceDelta.Decode(largest,same,largest.Length).AsSpan().SequenceEqual(largest),
            "maximal 65536 tile run");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(largest,same,largest.Length+1),"oversized reconstruction");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(original,new byte[WorkspaceDelta.MaxBytes+1],1),"oversized patch");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(original,[0,0,0],1),"short literal");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(original,[1,0,0,1,0,0],512),"split duplicate");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(original,[1,0,0,0],256),"trailing bytes");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(original,[2,0,0],original.Length+1),"negative copy");
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(original,[1,255,255],1),"oversized copy");
        CheckSamePositionRuns();
        byte[] changed=new byte[WorkspaceDelta.MaxBytes+1];
        random.NextBytes(changed);
        Require(WorkspaceDelta.Encode(largest,changed,int.MaxValue)==null,"literal budget");
        foreach(int shift in new[]{-259,-1,1,256,500})
        {
            byte[] target=[..original.AsSpan(0,3701),..original.AsSpan(3701-shift)];
            var patch=WorkspaceDelta.Encode(original,target,1024);
            Require(patch!=null && WorkspaceDelta.Decode(original,patch,target.Length).AsSpan().SequenceEqual(target),
                "shifted suffix "+shift);
        }

        // v1 的开销可由确切的物理页数计算，不在临时目录重复生成另一份大日志。
        void Measure(string name,int count,WorkspaceName[] names,bool append)
        {
            string path=Sample(name,[]);
            var data=WorkspaceData.Original(0);
            byte[] block=new byte[65536],latest=[];
            random.NextBytes(block);
            long v1=0,actual=0,chunkBytes=0;
            using(var log=Open(path))
            {
                for(int i=1;i<=count;i++)
                {
                    if(append)
                    {
                        block[0]=(byte)i;
                        data=data.Write(log,null,data.Length,block);
                        chunkBytes+=Physical(block.Length+36);
                    }
                    var content=new WorkspaceContent(2,32,1,2,(ulong)i,(ulong)i,data);
                    latest=new WorkspaceManifest(1UL<<63,names,[content]).Encode();
                    v1+=Physical(latest.Length)+page;
                    long before=log.FileBytes;
                    log.Commit(latest);
                    actual+=log.FileBytes-before;
                }
                Require(actual+page+chunkBytes==log.FileBytes && actual<(append?v1*2/3:v1/10),
                    "physical metadata savings "+name);
            }
            using var f=new WorkspaceFile(path);
            using var reopened=new WorkspaceLog(f,id,false);
            long v1Read=(count+1L)*page+Physical(latest.Length);
            Require(reopened.Generation==count && reopened.RecoveredTailBytes==0 &&
                reopened.Metadata!.AsSpan().SequenceEqual(latest) && f.BytesRead<=v1Read+page,
                "recover using at most one extra patch page "+name);
            Console.WriteLine($"PASS {name} commits={count}, metadata bytes incl. seals v1={v1} new={actual}, "+
                $"reopen bytes v1={v1Read} new={f.BytesRead}, data record bytes={chunkBytes}");
            var manifest=WorkspaceManifest.Decode(reopened.Metadata!);
            if(append)
            {
                byte[] read=new byte[block.Length];
                var saved=manifest.Contents[0].Data!;
                Require(saved.Read(reopened,null,saved.Length-block.Length,read)==read.Length &&
                    read.AsSpan().SequenceEqual(block),"recovered final append content");
            }
        }
        Measure("append-64KiB",384,[],true);
        var many=Enumerable.Range(3,1024).Select(i=>new WorkspaceName((ulong)i,1,new string('测',245)+i,false,false)).ToArray();
        Measure("large-manifest",132,many,false);
        Console.WriteLine("PASS local workspace deltas: v1 checkpoints, interruptions, barriers, corruption, limits");
    }
}

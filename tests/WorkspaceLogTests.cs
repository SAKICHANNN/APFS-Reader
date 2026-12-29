using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class WorkspaceFile(string path):FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None,1)
    {
        internal bool FailRead;
        internal int FailingFlush;
        internal int? PartialWrite;
        internal long BytesRead;
        public override int Read(Span<byte> target)
        {
            if(FailRead)throw new IOException("模拟读取失败");
            int n=base.Read(target);
            BytesRead+=n;
            return n;
        }
        public override void Write(ReadOnlySpan<byte> data)
        {
            if(PartialWrite is int count)
            {
                base.Write(data[..count]);
                throw new IOException("模拟写入中断");
            }
            base.Write(data);
        }
        public override void Flush(bool flushToDisk)
        {
            if(flushToDisk && --FailingFlush==0)throw new IOException("模拟刷盘失败");
            base.Flush(flushToDisk);
        }
    }

    internal static void WorkspaceLogTests(string root)
    {
        const int page=4096;
        string id=new('a',64);
        string dir=Directory.CreateDirectory(Path.Combine(root,"workspace-"+Guid.NewGuid().ToString("N"))).FullName;
        string Sample(string name,ReadOnlySpan<byte> bytes)
        {
            string path=Path.Combine(dir,name);
            using var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            f.Write(bytes);
            return path;
        }
        WorkspaceLog OpenLog(string path,bool create=false)=>
            new(new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None),id,create);
        void Check(WorkspaceLog log,WorkspaceChunk chunk,byte[] data)
        {
            var actual=new byte[data.Length];
            log.Read(chunk,actual);
            Require(actual.AsSpan().SequenceEqual(data),"workspace complete block");
        }

        string main=Sample("history",[]);
        Reject<InvalidDataException>(()=>OpenLog(main),"no implicit initialization");
        Reject<InvalidDataException>(()=>new WorkspaceLog(new WorkspaceFile(main),new string('z',64),true),"bad source hex");
        Require(new FileInfo(main).Length==0,"failed open leaves empty file unchanged");
        byte[] data=new byte[65536],meta=new byte[4080];
        new Random(153).NextBytes(data);
        new Random(154).NextBytes(meta);
        WorkspaceChunk chunk;
        using(var log=OpenLog(main,true))
        {
            Require(log.Generation==0 && log.Metadata==null && log.RecoveredTailBytes==0,"clean new workspace");
            Reject<ArgumentOutOfRangeException>(()=>log.Append([]),"empty chunk");
            Reject<ArgumentOutOfRangeException>(()=>log.Append(new byte[65537]),"large chunk");
            Reject<ArgumentOutOfRangeException>(()=>log.Commit([]),"empty metadata");
            Reject<ArgumentOutOfRangeException>(()=>log.Commit(new byte[16*1024*1024+1]),"large metadata");
            chunk=log.Append(data);
            Require(chunk.Offset==page && chunk.Length==data.Length,"first chunk bounds");
            Reject<ArgumentException>(()=>log.Read(chunk,new byte[1]),"partial destination");
            Check(log,chunk,data);
            log.Commit("first"u8);
            Require(log.Generation==1 && log.Metadata!.AsSpan().SequenceEqual("first"u8),"first commit");
        }
        byte[] first=File.ReadAllBytes(main);
        var owned=new WorkspaceFile(main);
        Reject<InvalidDataException>(()=>new WorkspaceLog(owned,new string('b',64),true),"source mismatch");
        Require(!owned.CanRead && File.ReadAllBytes(main).AsSpan().SequenceEqual(first),"mismatch closes without changing file");
        using(var log=new WorkspaceLog(new WorkspaceFile(main),id.ToUpperInvariant(),true))
        {
            Check(log,chunk with {Sha256=chunk.Sha256.ToLowerInvariant()},data);
            Check(log,log.Append([11]),[11]);
            byte[] copy=(byte[])meta.Clone();
            log.Commit(copy);
            copy[0]^=1;
            log.Metadata![1]^=1;
            Require(log.Generation==2 && log.Metadata!.AsSpan().SequenceEqual(meta),"snapshot is immutable");
        }
        byte[] both=File.ReadAllBytes(main);
        Require(both.AsSpan(0,first.Length).SequenceEqual(first),"prior commit unchanged");
        using(var log=OpenLog(main))
        {
            Require(log.Generation==2 && log.Metadata!.AsSpan().SequenceEqual(meta),"latest intact snapshot");
            Check(log,chunk,data);
        }

        // 取两代之间不同位置的物理前缀，涵盖块、元数据、提交页以及它们的边界。
        int end=both.Length-first.Length;
        foreach(int n in new[]{0,1,8,63,page-1,page,page+1,2*page-1,2*page,end-page-1,end-page,end-page+1,end-40,end-1})
        {
            byte[] prefix=both[..(first.Length+n)];
            string cut=Sample("cut-"+n,prefix);
            using(var log=OpenLog(cut))
            {
                Require(log.Generation==1 && log.Metadata!.AsSpan().SequenceEqual("first"u8) &&
                    log.RecoveredTailBytes==n,"visible interrupted tail "+n);
                Check(log,chunk,data);
                var test=log.Append(data);
                Require(test.Offset>=prefix.Length,"never cover tail");
                Check(log,test,data);
            }
            using(var log=OpenLog(cut))
            {
                Require(log.Generation==1 && log.RecoveredTailBytes>n,"dispose never commits");
                log.Commit("resumed"u8);
            }
            using(var log=OpenLog(cut))
            {
                Require(log.Generation==2 && log.RecoveredTailBytes==0 &&
                    log.Metadata!.AsSpan().SequenceEqual("resumed"u8),"resumed after interruption");
            }
            Require(File.ReadAllBytes(cut).AsSpan(0,prefix.Length).SequenceEqual(prefix),"original tail retained");
        }

        foreach(int pos in new[]{0,8,first.Length-64,both.Length-3*page+16,both.Length-page,both.Length-40,both.Length-1})
        {
            byte[] bad=(byte[])both.Clone();
            bad[pos]^=1;
            string corrupt=Sample("corrupt-"+pos,bad);
            Reject<InvalidDataException>(()=>OpenLog(corrupt,true),"damaged header, chain, snapshot or seal "+pos);
            Require(File.ReadAllBytes(corrupt).AsSpan().SequenceEqual(bad),"no rollback or repair");
        }
        byte[] moved=(byte[])both.Clone();
        both.AsSpan(page,page).CopyTo(moved.AsSpan(^page));
        Reject<InvalidDataException>(()=>OpenLog(Sample("misdirected",moved)),"data page cannot hide seal");
        byte[] erased=both[..(first.Length+page)];
        erased.AsSpan(first.Length-2*page,2*page).Clear();
        Reject<InvalidDataException>(()=>OpenLog(Sample("erased",erased)),"erased commit cannot resemble recovery gap");
        string direct=Sample("direct-resume",both[..^3]);
        using(var log=OpenLog(direct))log.Commit("resumed"u8);
        using(var log=OpenLog(direct))
        {
            Require(log.Generation==2 && log.Metadata!.AsSpan().SequenceEqual("resumed"u8),"resumed snapshot without data");
            log.Append(both.AsSpan(^page));
        }
        using(var log=OpenLog(direct))
            Require(log.Generation==2 && log.RecoveredTailBytes==2*page,"embedded seal is ordinary payload");
        byte[] changed=(byte[])both.Clone();
        changed[chunk.Offset+55]^=1;
        using(var log=OpenLog(Sample("changed",changed)))
        {
            var dest=new byte[data.Length];
            Reject<InvalidDataException>(()=>log.Read(chunk,dest),"body corruption on first use");
            Require(!dest.AsSpan().ContainsAnyExcept((byte)0),"failed read hides partial bytes");
            Reject<IOException>(()=>log.Commit("unsafe"u8),"corruption locks commits");
        }
        foreach(var bad in new[]{chunk with{Offset=0},chunk with{Offset=long.MaxValue},chunk with{Offset=page+1},
            chunk with{Offset=2*page},chunk with{Length=1},chunk with{Sha256=new string('c',64)},chunk with{Sha256="ab"}})
        {
            using var log=OpenLog(main);
            Reject<InvalidDataException>(()=>log.Read(bad,new byte[bad.Length]),"invalid block reference");
            Reject<IOException>(()=>log.Append([1]),"bad reference locks append");
        }
        using(var f=new WorkspaceFile(main))
        using(var log=new WorkspaceLog(f,id,false))
        {
            f.FailRead=true;
            Reject<IOException>(()=>Check(log,chunk,data),"physical read failure");
            f.FailRead=false;
            Reject<IOException>(()=>Check(log,chunk,data),"read failure locks further reads");
        }

        foreach(int phase in new[]{1,2})
        {
            string name=Sample("barrier-"+phase,first);
            using(var f=new WorkspaceFile(name))
            using(var log=new WorkspaceLog(f,id,false))
            {
                f.FailingFlush=phase;
                Reject<IOException>(()=>log.Commit(meta),"failing durability barrier");
                Require(log.Generation==1 && log.Metadata!.AsSpan().SequenceEqual("first"u8),"no premature acknowledgement");
                Reject<IOException>(()=>log.Commit(meta),"barrier failure locks commit");
            }
            // 第二次刷新报错时，完整的提交页仍可能已写出。不能假称已回滚。
            using var reopened=OpenLog(name);
            Require(reopened.Generation==phase,"recover physically available commit");
        }

        string interrupted=Sample("multiple-interruptions",both.AsSpan(0,both.Length-1));
        for(int i=1;i<=3;i++)
        {
            using var f=new WorkspaceFile(interrupted);
            using var log=new WorkspaceLog(f,id,false);
            f.PartialWrite=i;
            Reject<IOException>(()=>log.Append(data),"interruption during recovery");
            Reject<IOException>(()=>log.Append(data),"write failure locks append");
        }
        using(var log=OpenLog(interrupted))
        {
            Require(log.Generation==1 && log.RecoveredTailBytes>end,"consecutive interrupted writes");
            log.Commit([1]);
        }

        string scale=Sample("scale",[]);
        byte[] full=new byte[16*1024*1024];
        full[0]=8;
        full[^1]=9;
        using(var log=OpenLog(scale,true))
        {
            log.Commit(full);
            full[0]=0;
        }
        using(var log=OpenLog(scale))
        {
            Require(log.Metadata is {Length:16*1024*1024} saved && saved[0]==8 && saved[^1]==9,"maximum snapshot");
            Parallel.For(0,16,i=>Check(log,log.Append([(byte)i]),[(byte)i]));
            for(int i=1;i<=20;i++)log.Commit([(byte)i]);
        }
        using(var f=new WorkspaceFile(scale))
        using(var log=new WorkspaceLog(f,id,false))
        {
            Require(log.Generation==21 && log.Metadata is [20] && log.RecoveredTailBytes==0,"many commits");
            Require(f.BytesRead is >0 and <=23*page,"no full scan of historical payloads");
        }
        Console.WriteLine("PASS local workspace log: binding, interruptions, barriers, damage, bounds, history");
    }
}

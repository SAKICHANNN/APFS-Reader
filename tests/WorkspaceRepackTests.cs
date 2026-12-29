using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class RepackFile(string path):FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None,1)
    {
        internal long Flip=-1;
        internal Action<long>? Hook;
        public override int Read(Span<byte> data)
        {
            long at=Position;
            int n=base.Read(data);
            if(Flip>=at && Flip<at+n)data[(int)(Flip-at)]^=1;
            Hook?.Invoke(at);
            return n;
        }
    }

    public static void WorkspaceRepackTests(string root)
    {
        const int page=65536;
        const long free=1L<<30;
        string id=new('a',64);
        string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","repack-"+Guid.NewGuid().ToString("N"))).FullName;
        string Sample(ReadOnlySpan<byte> contents=default)
        {
            string path=Path.Combine(dir,Guid.NewGuid().ToString("N")+".apfswork");
            using var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            f.Write(contents);
            return path;
        }
        WorkspaceLog Open(string path)=>new(new WorkspaceFile(path),id,true);
        WorkspaceLog Empty()=>Open(Sample());
        static long Physical(int bytes)=>(bytes+4071)/4072*4096L;
        using var media=new BufferSource(new byte[4096*8]);
        byte[] raw=new byte[page+239];
        new Random(139).NextBytes(raw);
        var folder=new Entry(null,"","",2,EntryKind.Folder,0,null,null,null,null);
        Entry FileNode(string name,ulong key)=>new(folder,name,name,key,EntryKind.File,raw.Length,
            null,null,new Inline(raw,"synthetic"),null);
        var a=FileNode("a",11);
        var b=FileNode("b",11);
        var c=FileNode("c",11);
        a.NameSet=b.NameSet=c.NameSet=[a,b,c];
        folder.Populate([a,b,c,FileNode("truncated",12)]);
        var volume=new VolumeHeader(1,20,2,"synthetic",Guid.Empty,2,0,0,null,3,4,0,1,null);
        var catalog=new Catalog(new Blocks(media,4096,8),volume,new(),folder,
            new(0,0,0,2,0,4,4,0,0,4*raw.Length),false,ct=>ct.ThrowIfCancellationRequested(),
            new(true,0,0,0,0,0,0,"synthetic"),DetachedIndex.Empty,[]);
        void Review()=>catalog.Access.Publish(catalog,new(new(20,0,0,4096,0,1,1,1,0,0,null),
            catalog.Initial,DetachedIndex.Empty.Stats,[],"fixed"),default);
        byte[] noEdits=new WorkspaceManifest(WorkspaceTree.FirstNew,[],[]).Encode();
        using(var source=Empty())
        using(var output=Empty())
        {
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,source,output),"no source commit");
            source.Commit(noEdits);
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,source,output),"missing allocation review");
            Review();
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,source,source),"same log");
            using var other=new WorkspaceLog(new WorkspaceFile(Sample()),new string('b',64),true);
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,source,other),"different identity");
            var result=WorkspaceRepack.Copy(catalog,source,output);
            Require(result is {Blocks:0,PayloadBytes:0} && output.Metadata!.AsSpan().SequenceEqual(noEdits),
                "committed empty manifest");
            using var modified=Empty();
            var initial=new WorkspaceTree(catalog,source,()=>free);
            var later=new WorkspaceTree(catalog,modified,()=>free);
            var alias=later.Find(@"\b")!;
            later.Write(alias,0,[55]);
            var snapshot=WorkspaceTree.RepackSnapshot(catalog,modified,default);
            var changed=initial.EarlierExamples(snapshot,default);
            Require(changed.Total==3 && changed.Examples.Select(n=>n.Name).SequenceEqual(["a","b","c"]),
                "one edited body has three visible earlier names");
            later.Delete(later.Find(@"\a")!);
            snapshot=WorkspaceTree.RepackSnapshot(catalog,modified,default);
            changed=initial.EarlierExamples(snapshot,default);
            Require(changed.Total==3 && changed.Examples[0].Name=="a","removed alias shown before surviving edits");
            Reject<OperationCanceledException>(()=>initial.EarlierExamples(snapshot,new CancellationToken(true)),
                "cancellable earlier-name comparison");
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,source,output),"committed target");
        }

        string history=Sample(),packed=Sample();
        long generation;
        WorkspaceManifest before;
        byte[] shared=(byte[])raw.Clone();
        using(var log=Open(history))
        {
            var tree=new WorkspaceTree(catalog,log,()=>free);
            var survivor=tree.Find(@"\b")!;
            tree.Write(survivor,7,"dead payload not copied"u8);
            tree.Write(survivor,0,raw.AsSpan(0,page));
            tree.Write(survivor,7,"live"u8);
            "live"u8.CopyTo(shared.AsSpan(7));
            tree.Delete(tree.Find(@"\a")!);
            tree.Rename(survivor,@"\renamed",false);
            tree.Basic(survivor,34,10,20,30,40);
            var shortFile=tree.Find(@"\truncated")!;
            tree.Resize(shortFile,13);
            tree.Resize(shortFile,131);
            var parent=tree.Create(@"\older",true,0);
            var sparse=tree.Create(@"\older\sparse",false,0);
            tree.Write(sparse,0,"top"u8);
            tree.Write(sparse,4L*page+11,"tail"u8);
            tree.Rename(parent,@"\保留",false);
            var removed=tree.Create(@"\removed",false,0);
            tree.Write(removed,0,"unreachable payload"u8);
            tree.Delete(removed);
            for(int i=0;i<9;i++)tree.Create(@"\"+new string('长',185)+i,false,0);
            tree.Basic(sparse,35,101,102,103,104);
            before=WorkspaceManifest.Decode(log.Metadata!);
            generation=log.Generation;
        }
        byte[] original=File.ReadAllBytes(history);
        Require(original.AsSpan(^8).SequenceEqual("COMMIT02"u8) && original.AsSpan().IndexOf("unreachable payload"u8)>=0,
            "source uses delta, preserves obsolete history");
        var live=before.Contents.SelectMany(item=>item.Data?.Blocks.Values.AsEnumerable()??[]).ToArray();
        Require(live.Length==3,"shared hard-link content stored once");
        using(var input=new RepackFile(history))
        using(var source=new WorkspaceLog(input,id,false))
        using(var output=Open(packed))
        {
            long obsolete=original.AsSpan().IndexOf("unreachable payload"u8)-52;
            input.Hook=at=>{if(at==obsolete)throw new IOException("不应复制已删除的数据块");};
            List<ScanProgress> reports=[];
            var result=WorkspaceRepack.Copy(catalog,source,output,progress:new OnLocalProgress(reports.Add));
            long exact=2*4096+Physical(output.Metadata!.Length)+live.Sum(chunk=>Physical(chunk.Length+36));
            Require(result==new WorkspaceRepackResult(original.Length,exact,generation,live.Length,
                live.Sum(chunk=>(long)chunk.Length),0) && output.Generation==1 && exact<original.Length,
                "only one checkpoint and exactly the reachable data blocks");
            Require(reports.Count(x=>x.Count==live.Length && x.Total==live.Length)==2,"copy and reread progress");
            Console.WriteLine($"PASS repack generation={generation}, bytes={original.Length}->{exact}, blocks={live.Length}");
        }
        Require(File.ReadAllBytes(history).AsSpan().SequenceEqual(original),"original untouched");
        byte[] saved=File.ReadAllBytes(packed);
        Require(saved.AsSpan().IndexOf("dead payload not copied"u8)<0 &&
            saved.AsSpan().IndexOf("unreachable payload"u8)<0,"discard replaced and deleted blocks");
        using(var log=Open(packed))
        {
            var after=WorkspaceManifest.Decode(log.Metadata!);
            Require(after.NextKey==before.NextKey && after.Names.SequenceEqual(before.Names) &&
                after.Contents.Length==before.Contents.Length,"preserve key space, renames and tombstones");
            foreach(var (old,item) in before.Contents.Zip(after.Contents))
            {
                Require((item with{Data=old.Data})==old && item.Data?.Length==old.Data?.Length &&
                    item.Data?.SourceLimit==old.Data?.SourceLimit,"only page offsets may change");
                if(old.Data!=null)Require(item.Data!.Blocks.Select(x=>(x.Key,x.Value.Length,x.Value.Sha256))
                    .SequenceEqual(old.Data.Blocks.Select(x=>(x.Key,x.Value.Length,x.Value.Sha256))),
                    "logical page identity");
            }
            var tree=new WorkspaceTree(catalog,log,()=>free);
            var survivor=tree.Find(@"\renamed")!;
            var content=new byte[raw.Length];
            Require(tree.Find(@"\a")==null && survivor.Body==tree.Find(@"\c")!.Body &&
                survivor.Body.Links==2 && survivor.Info.Key!=survivor.Key &&
                tree.Read(survivor,0,content)==content.Length && content.AsSpan().SequenceEqual(shared),
                "deleted anchor, shared revision, inherited suffix");
            var sparse=tree.Find(@"\保留\sparse")!;
            byte[] data=new byte[4*page+15];
            Require(tree.Read(sparse,0,data)==data.Length && data.AsSpan(0,3).SequenceEqual("top"u8) &&
                !data.AsSpan(3,data.Length-7).ContainsAnyExcept((byte)0) && data.AsSpan(^4).SequenceEqual("tail"u8),
                "sparse file through renamed directory");
            Require(tree.Read(tree.Find(@"\truncated")!,0,content)==131 && content.AsSpan(0,13).SequenceEqual(raw.AsSpan(0,13)) &&
                !content.AsSpan(13,118).ContainsAnyExcept((byte)0),"no resurrected bytes after truncate and expand");
            Require(tree.Create(@"\next",false,0).Key==before.NextKey,"independent future edits use preserved counter");
        }

        using(var bad=Empty())
        using(var target=Empty())
        {
            bad.Commit(new WorkspaceManifest(WorkspaceTree.FirstNew,[new(999,1,"absent",false,false)],[]).Encode());
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,bad,target),"valid bytes but no source entry");
            Require(target.FileBytes==4096,"validate source before copying");
        }
        string tailPath=Sample(original);
        using(var pending=Open(tailPath))
        using(var output=Empty())
        {
            pending.Append([1]);
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,pending,output),"same-handle uncommitted source");
            Require(pending.Faulted && output.FileBytes==4096,"probe refuses changed tail without touching target");
        }
        using(var recovered=Open(tailPath))
        using(var output=Empty())
        {
            Require(recovered.RecoveredTailBytes==4096,"reopened pending tail");
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,recovered,output),"recovered source tail");
        }
        using(var source=Open(history))
        using(var output=Empty())
        {
            output.Append([1]);
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,source,output),"same-handle pending target");
        }
        foreach(long offset in new[]{original.Length-40L,live[0].Offset+52})
        {
            using var file=new RepackFile(history);
            using var source=new WorkspaceLog(file,id,false);
            using var target=Empty();
            file.Flip=offset;
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,source,target),"source seal or live block changed");
            Require(source.Faulted && target.Generation==0,"bad source never commits");
        }
        foreach(long offset in new[]{8,4096+52})
        {
            using var source=Open(history);
            using var file=new RepackFile(Sample());
            using var target=new WorkspaceLog(file,id,true);
            var fault=new OnLocalProgress(_=>{if(target.Generation==1)file.Flip=offset;});
            Reject<InvalidDataException>(()=>WorkspaceRepack.Copy(catalog,source,target,progress:fault),
                "reread detects target header or live block corruption");
            Require(target.Generation==1 && target.Faulted && !source.Faulted,"committed target is not verified after failure");
        }
        foreach(int phase in new[]{0,1,2,3})
        {
            using var source=Open(history);
            using var file=new WorkspaceFile(Sample());
            using var target=new WorkspaceLog(file,id,true);
            if(phase is 1 or 2)file.FailingFlush=phase;
            var fault=new OnLocalProgress(p=>
            {
                if(phase==0 && p.Count==1)file.PartialWrite=17;
                if(phase==3 && target.Generation==1)file.FailRead=true;
            });
            Reject<IOException>(()=>WorkspaceRepack.Copy(catalog,source,target,progress:fault),
                "short write, both durability barriers and post-commit read");
            Require(target.Faulted && !source.Faulted && target.Generation==(phase==3?1:0),"destination failure isolation");
        }
        for(int phase=0;phase<4;phase++)
        {
            using var stop=new CancellationTokenSource();
            using var file=new RepackFile(history);
            using var source=new WorkspaceLog(file,id,false);
            using var output=Empty();
            if(phase==0)stop.Cancel();
            if(phase==1)file.Hook=at=>{if(at==original.Length-4096)stop.Cancel();};
            var cancel=new OnLocalProgress(p=>
            {
                if(phase==2 && p.Count==1 || phase==3 && output.Generation==1 && p.Count==p.Total)stop.Cancel();
            });
            Reject<OperationCanceledException>(()=>WorkspaceRepack.Copy(catalog,source,output,stop.Token,cancel),
                "cancellation before copy, during chain, block and last verification");
            Require(!source.Faulted && output.Generation==(phase==3?1:0),"no premature success on cancellation");
        }
        using(var source=Open(history))
        using(var output=Empty())
        {
            var stale=new OnLocalProgress(p=>{if(p.Count==1)Review();});
            Reject<IOException>(()=>WorkspaceRepack.Copy(catalog,source,output,progress:stale),"catalog policy changed during copy");
            Require(output.Generation==0,"changed source review prevents commit");
        }
        Require(File.ReadAllBytes(history).AsSpan().SequenceEqual(original),"all verification and failure paths preserve source bytes");
        Console.WriteLine("PASS workspace repack: source binding, replay, sparse data, hard links, faults, cancellation");
    }
}

using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceRecoveryTests(string root)
    {
        const int page=4096;
        int before=count;
        string dir=Path.GetFullPath(Path.Combine(root,"scratch","recover-"+Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(dir);
        Console.WriteLine("RECOVERY  "+dir);
        string Work(string name)=>Path.Combine(dir,name+".apfswork");
        string Image(string name)=>Path.Combine(dir,name+".apfs");
        static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexString(SHA256.HashData(data));
        static string Digest(string path)
        {
            using var file=File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(file));
        }
        var inputs=new Dictionary<string,string>();
        string Fixture(string stem,ReadOnlySpan<byte> bytes)
        {
            string path=Work(stem);
            using var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            f.Write(bytes);
            inputs.Add(path,Hash(bytes));
            return path;
        }
        void Unchanged()
        {
            foreach(var p in inputs)Require(Digest(p.Key)==p.Value,"changed original "+Path.GetFileName(p.Key));
        }
        var seed=NativeImages.Create(Image("blank"),4,"恢复核验");
        var wrong=NativeImages.Create(Image("other"),4,seed.Label);
        inputs.Add(seed.Path,seed.Sha256);
        inputs.Add(wrong.Path,wrong.Sha256);
        var choice=new DriveRequest{Images=[seed.Path],ExpectedContainer=seed.ContainerId,Volume=seed.VolumeId};
        byte[] data=new byte[70001];
        new Random(735).NextBytes(data);
        const string final=@"\目录\长文稿 📷.bin";
        int keep;
        long generation,originalBlock,liveBlock;
        string identity;
        using(var session=Session.Image(seed.Path))
        {
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            session.CheckSpace();
            identity=session.WorkspaceIdentity();
            using var pin=WorkspaceFileGuard.Open(Work("model"),true);
            using var log=new WorkspaceLog(pin.Stream,identity,true);
            var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
            tree.Create(@"\目录",true,0);
            var file=tree.Create(@"\目录\临时",false,0);
            tree.Write(file,0,[42]);
            originalBlock=file.Info.Data!.Blocks[0].Offset;
            tree.Write(file,0,data);
            liveBlock=file.Info.Data!.Blocks[0].Offset;
            tree.Rename(file,final,false);
            for(int i=0;i<22;i++)tree.Create(@"\目录\"+new string('字',72)+i,true,0);
            // A no-op manifest commit exercises the authenticated delta path.
            log.Commit(log.Metadata!);
            keep=checked((int)log.FileBytes);
            generation=log.Generation;
            tree.Write(file,0,"discarded draft"u8);
        }
        var history=File.ReadAllBytes(Work("model"));
        inputs.Add(Work("model"),Hash(history));
        var prefix=history[..keep];
        Require(prefix.AsSpan(^8).SequenceEqual("COMMIT02"u8) && history.AsSpan(keep,8).SequenceEqual("BLOCK001"u8),
            "delta commit then an interrupted data record");
        string clean=Fixture("clean",prefix);
        string cut=Fixture("cut",history[..(keep+page+101)]);
        Console.WriteLine($"RECOVERY-INPUTS  {Path.GetFileName(dir)} {inputs[seed.Path]} {inputs[cut]} {inputs[clean]} {inputs[wrong.Path]}");
        string staged=Fixture("metadata",history[..^page]);
        using(var pin=WorkspaceFileGuard.Examine(cut))
        using(var log=new WorkspaceLog(pin.Stream,identity,false))
        {
            Require(!pin.Stream.CanWrite && log.Generation==generation && log.RecoveredTailBytes==page+101 &&
                pin.Stream.Length==keep+page+101,"read-only recovery never truncates");
            log.VerifyCommitted();
            Reject<IOException>(()=>WorkspaceRecovery.Recover(choice,cut,Work("busy")),"source must be exclusive");
        }
        Reject<InvalidDataException>(()=>choice.MaintainWorkspace(cut),"ordinary check still refuses tail");
        Reject<InvalidDataException>(()=>NativeImages.Save(seed.Path,cut,Image("strict")),"ordinary save still refuses tail");
        Reject<InvalidDataException>(()=>WorkspaceRecovery.Recover(choice,clean,Work("unused")),"no clean-log fallback");
        Reject<InvalidDataException>(()=>WorkspaceRecovery.Recover(choice,cut,Work("unused"),Hash(prefix)),
            "expected hash covers the source tail");
        Reject<InvalidDataException>(()=>WorkspaceRecovery.Recover(new(){Images=[wrong.Path]},cut,Work("unused")),
            "same geometry, different source");
        Reject<IOException>(()=>WorkspaceRecovery.Recover(choice,cut,cut.ToUpperInvariant()),"no in-place repair");
        Reject<IOException>(()=>WorkspaceRecovery.Recover(choice,cut,Image("wrong-ext")),"workspace suffix only");
        Reject<IOException>(()=>WorkspaceRecovery.Recover(choice,cut,clean),"keep occupied destination");
        Reject<OperationCanceledException>(()=>WorkspaceRecovery.Recover(choice,cut,Work("unused"),cancel:new(true)),
            "early cancellation");
        void RejectCut(string name,byte[] damaged)
        {
            var candidate=Fixture(name,damaged);
            Reject<InvalidDataException>(()=>WorkspaceRecovery.Recover(choice,candidate,Work("unused")),name);
            Require(!File.Exists(Work("unused")),"no output from "+name);
        }
        byte[] Corrupt(long at)
        {
            var bytes=history[..(keep+page+101)];
            bytes[at]^=1;
            return bytes;
        }
        RejectCut("no-commit",history[..(page+80)]);
        RejectCut("garbage",[..prefix,1,2,3]);
        RejectCut("partial-seal",history[..^17]);
        RejectCut("last-seal",Corrupt(keep-40));
        RejectCut("previous-seal",Corrupt(page*3-40));
        RejectCut("old-snapshot",Corrupt(page+60));
        RejectCut("retired-block",Corrupt(originalBlock+52));
        RejectCut("live-block",Corrupt(liveBlock+52));
        RejectCut("delta",Corrupt(keep-2*page+19));
        RejectCut("short-offset",Corrupt(keep+page+8));
        RejectCut("unknown-page",Corrupt(keep));
        // A perfectly sealed manifest is still invalid if it borrows a block
        // found only after the authenticated commit that supposedly owns it.
        string forward=Work("forward");
        using(var pin=WorkspaceFileGuard.Open(forward,true))
        using(var log=new WorkspaceLog(pin.Stream,identity,true))
        {
            const ulong key=WorkspaceTree.FirstNew;
            var file=new WorkspaceData(1,0,new(){[0]=new(3*page,1,Hash([5]))});
            log.Commit(new WorkspaceManifest(key+1,[new(key,1,"future",false,false)],
                [new(key,WorkspaceTree.Archive,1,2,3,4,file)]).Encode());
            Require(log.Append([5]).Offset==3*page,"future block fixture");
        }
        inputs.Add(forward,Digest(forward));
        Reject<InvalidDataException>(()=>WorkspaceRecovery.Recover(choice,forward,Work("unused")),"forward reference");
        string missing=Work("missing-parent");
        using(var pin=WorkspaceFileGuard.Open(missing,true))
        using(var log=new WorkspaceLog(pin.Stream,identity,true))
        {
            const ulong key=WorkspaceTree.FirstNew;
            log.Commit(new WorkspaceManifest(key+1,[new(key,5,"orphan",true,false)],
                [new(key,WorkspaceTree.Directory,1,2,3,4,null)]).Encode());
            log.Append("pending"u8);
        }
        inputs.Add(missing,Digest(missing));
        Reject<InvalidDataException>(()=>WorkspaceRecovery.Recover(choice,missing,Work("unused")),"missing directory");
        Require(!File.Exists(Work("unused")) && !File.Exists(Work("busy")) && !File.Exists(Image("strict")) &&
            !Directory.EnumerateFiles(dir,"*.partial").Any(),"validation never stages malformed inputs");
        foreach(var source in new[]{cut,staged})
        {
            string path=source+".copy.apfswork";
            var result=WorkspaceRecovery.Recover(choice,source,path,inputs[source].ToLowerInvariant());
            Require(result.SourceId==identity && result.Generation==generation && result.TargetBytes==keep &&
                result.SourceBytes==new FileInfo(source).Length && result.RecoveredTailBytes==result.SourceBytes-keep &&
                result.SourceSha256==inputs[source] && result.TargetSha256==Hash(prefix) &&
                result.Blocks==2 && result.PayloadBytes==data.Length && result.Warning.Contains("舍去") &&
                File.ReadAllBytes(path).AsSpan().SequenceEqual(prefix),"exact byte-for-byte committed prefix");
            inputs.Add(path,result.TargetSha256);
            Require(choice.MaintainWorkspace(path).Generation==generation,"normal verification accepts recovered prefix");
            Reject<InvalidDataException>(()=>choice.MaintainWorkspace(source),"original still has its tail");
        }
        var image=NativeImages.Save(seed.Path,cut+".copy.apfswork",Image("recovered"),expectedWorkspace:Hash(prefix));
        using(var session=Session.Image(image.Path))
        {
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            var saved=catalog.Root.Descendants().Single(e=>!e.IsFolder);
            var actual=new byte[data.Length];
            catalog.Read(saved,0,actual);
            Require(saved.OriginalPath==final.Replace('\\','/') && saved.Length==actual.Length &&
                actual.AsSpan().SequenceEqual(data) && image.Folders==23,"saved namespace, content and complete length");
        }
        string large=Work("large"),largeCopy=Work("large-copy");
        using(var session=Session.Image(seed.Path))
        {
            var view=session.Inspect(session.Layout.Single());
            var c=session.Read(view.Selection.Volumes.Single());
            session.CheckSpace();
            using var pin=WorkspaceFileGuard.Open(large,true);
            using var log=new WorkspaceLog(pin.Stream,identity,true);
            var tree=new WorkspaceTree(c,log,pin.AvailableBytes);
            var entry=tree.Create(@"\large",false,0);
            tree.Write(entry,0,new byte[(1<<20)+4097]);
            log.Append("pending"u8);
        }
        inputs.Add(large,Digest(large));
        var copied=WorkspaceRecovery.Recover(choice,large,largeCopy);
        Require(copied.Generation==2 && copied.TargetBytes>1<<20 && copied.RecoveredTailBytes==page &&
            copied.TargetSha256==Digest(largeCopy) && copied.TargetSha256==Hash(File.ReadAllBytes(large)[..^page]),
            "large prefix followed by a complete uncommitted block");
        int abandoned=0;
        foreach(string phase in new[]{"复读原件并写入恢复副本","准备发布已核对的恢复副本"})
        {
            using var stop=new CancellationTokenSource();
            var cancel=new OnLocalProgress(p=>{if(p.Step==phase)stop.Cancel();});
            Reject<OperationCanceledException>(()=>WorkspaceRecovery.Recover(choice,cut,Work("cancelled"),
                cancel:stop.Token,progress:cancel),"cancel before publication");
            Require(!File.Exists(Work("cancelled")) && Directory.EnumerateFiles(dir,"*.partial").Count()==++abandoned,
                "only a .partial can survive cancellation");
        }
        string race=Work("collision");
        var occupy=new OnLocalProgress(p=>
        {
            if(p.Step=="复读原件并写入恢复副本" && !inputs.ContainsKey(race))
                Fixture("collision","do not replace"u8);
        });
        Reject<IOException>(()=>WorkspaceRecovery.Recover(choice,cut,race,progress:occupy),"late no-replace race");
        Require(inputs.ContainsKey(race) && Directory.EnumerateFiles(dir,"*.partial").Count()==abandoned+1,
            "late failure retained stage only");
        Unchanged();
        Console.WriteLine($"PASS  {count-before} offline workspace recovery checks");
    }
}

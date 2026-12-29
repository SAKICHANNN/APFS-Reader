using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceMaintenanceTests(string root)
    {
        const string id="D6FEC7E04E890C5DB2008FEF6B6F67C5C0FEACA5E5D2B9A68A9139B0C149AF3A";
        const string demoHash="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
        const long reserve=128L<<20;
        Session.CheckWorkspaceRoom(reserve,0);
        Session.CheckWorkspaceRoom(reserve+123,123);
        Reject<IOException>(()=>Session.CheckWorkspaceRoom(reserve-1,0),"reserve before commit");
        Reject<IOException>(()=>Session.CheckWorkspaceRoom(reserve+122,123),"reserve plus exact remaining");
        Reject<IOException>(()=>Session.CheckWorkspaceRoom(long.MaxValue,long.MaxValue),"no overflow");
        Reject<IOException>(()=>Session.CheckWorkspaceRoom(long.MaxValue,-1),"more bytes than estimated");

        string dir=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch","maintenance-"+
            Guid.NewGuid().ToString("N")))).FullName;
        string At(string name)=>Path.Combine(dir,name+".apfswork");
        string Sample(string name,ReadOnlySpan<byte> bytes)
        {
            var path=At(name);
            using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(bytes);
            return path;
        }
        string Header(string name,string identity=id)
        {
            var path=At(name);
            using var pin=WorkspaceFileGuard.Open(path,true);
            using var log=new WorkspaceLog(pin.Stream,identity,true);
            return path;
        }
        using var session=Session.Demo();
        var blank=Header("empty");
        Reject<InvalidOperationException>(()=>session.ValidateWorkspace(blank),"selection required");
        var view=session.Inspect(session.Layout.Single());
        var catalog=session.Read(view.Selection.Volumes.Single());
        Require(catalog.SpaceReview==null,"demo not pre-reviewed");
        var empty=session.ValidateWorkspace(blank);
        var measuredEmpty=session.ValidateWorkspaceWithDigest(blank);
        Require(measuredEmpty==empty with{WorkspaceSha256=Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(blank)))},"measure an unchanged empty log");
        Require(empty==new WorkspaceMaintenanceResult(id,0,4096,0,0,4096,null,null) &&
            catalog.SpaceReview?.Consistent==true,"clean header and automatic space review");
        Reject<InvalidDataException>(()=>session.RepackWorkspace(blank,At("no-generation")),"no generation to repack");
        Require(!File.Exists(At("no-generation")),"no output before valid generation");
        Reject<InvalidDataException>(()=>session.ValidateWorkspace(Sample("zero",[])),"zero bytes");
        Reject<InvalidDataException>(()=>session.ValidateWorkspace(Sample("short",File.ReadAllBytes(blank)[..4095])),
            "interrupted header");
        Reject<InvalidDataException>(()=>session.ValidateWorkspace(Header("different",new string('1',64))),"wrong binding");
        Reject<IOException>(()=>session.ValidateWorkspace(blank+":other"),"reject data streams");
        Reject<OperationCanceledException>(()=>session.ValidateWorkspace(blank,new(true)),"early cancellation");

        string path=At("旧记录"),target=At("压实");
        long generation;
        var data=new byte[65536+4071];
        new Random(365).NextBytes(data);
        WorkspaceChunk live;
        using(var pin=WorkspaceFileGuard.Open(path,true))
        using(var log=new WorkspaceLog(pin.Stream,id,true))
        {
            var tree=new WorkspaceTree(catalog,log,()=>1L<<30);
            var file=tree.Create(@"\maintenance.bin",false,0);
            tree.Write(file,0,"discard this"u8);
            tree.Write(file,0,data);
            tree.Basic(file,35,99,100,101,102);
            live=file.Info.Data!.Blocks[1];
            generation=tree.Generation;
        }
        byte[] original=File.ReadAllBytes(path);
        using(var held=WorkspaceFileGuard.Open(path,false))
            Reject<IOException>(()=>session.ValidateWorkspace(path),"busy source");
        var reports=new List<ScanProgress>();
        var checkedLog=session.ValidateWorkspace(path,progress:new OnLocalProgress(reports.Add));
        var measured=session.ValidateWorkspaceWithDigest(path);
        Require(measured==checkedLog with{WorkspaceSha256=Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(original))} && File.ReadAllBytes(path).SequenceEqual(original),
            "digest covers complete source including retired bytes");
        Reject<OperationCanceledException>(()=>session.ValidateWorkspaceWithDigest(path,new(true)),"cancel digest");
        // A header, 17 physical pages for the first block, two for the second, one manifest and one seal.
        const long compact=22*4096L;
        Require(checkedLog==new WorkspaceMaintenanceResult(id,generation,original.Length,2,data.Length,compact,null,null)
            && checkedLog.PackedBytes<original.Length,"exact compact length across physical page boundaries");
        Require(reports.Count(x=>x.Step=="读取镜像文件" && x.Count==x.Total)==2 &&
            reports.Any(x=>x.Step=="校验当前工作区数据块" && x.Count==2 && x.Total==2),
            "full image reads before and after, current blocks");
        Reject<IOException>(()=>session.RepackWorkspace(path,path.ToUpperInvariant()),"same path ignoring case");
        Reject<ArgumentNullException>(()=>session.RepackWorkspace(path,null!),"missing destination cannot become validate");
        string occupied=Sample("occupied","leave intact"u8);
        Reject<IOException>(()=>session.RepackWorkspace(path,occupied),"never overwrite");
        Require(File.ReadAllBytes(occupied).AsSpan().SequenceEqual("leave intact"u8),"existing destination unchanged");

        string malformed=At("malformed");
        using(var pin=WorkspaceFileGuard.Open(malformed,true))
        using(var log=new WorkspaceLog(pin.Stream,id,true))log.Commit("not a manifest"u8);
        byte[] corrupted=(byte[])original.Clone();
        corrupted[live.Offset+52]^=1;
        foreach(string invalid in new[]{Sample("live-corruption",corrupted),malformed,
            Sample("incomplete",original[..^17]),Sample("tail",[..original,1,2,3])})
        {
            Reject<InvalidDataException>(()=>session.ValidateWorkspace(invalid),"damaged or incomplete input");
            Reject<InvalidDataException>(()=>session.RepackWorkspace(invalid,At("bad-output")),"damaged source never repacked");
            Require(!File.Exists(At("bad-output")),"no output on failed input validation");
        }
        using(var stop=new CancellationTokenSource())
        {
            var abort=new OnLocalProgress(p=>{if(p.Step=="校验当前工作区数据块" && p.Count==1)stop.Cancel();});
            Reject<OperationCanceledException>(()=>session.RepackWorkspace(path,At("early"),stop.Token,abort),
                "block verification cancellation");
            Require(!File.Exists(At("early")),"early cancellation before target creation");
        }
        bool nested=false;
        var changed=new OnLocalProgress(p=>
        {
            if(nested || p.Step!="校验当前工作区数据块")return;
            nested=true;
            Reject<InvalidOperationException>(()=>session.ValidateWorkspace(path),"no recursive maintenance");
            session.CheckSpace();
        });
        Reject<InvalidOperationException>(()=>session.RepackWorkspace(path,At("stale"),progress:changed),
            "changed review invalidates operation");
        Require(nested && !File.Exists(At("stale")),"stale policy before target");
        string[] Stages()=>Directory.GetFiles(dir,".apfs-*.partial");
        int prior=Stages().Length;
        string expected=measured.WorkspaceSha256!;
        Reject<InvalidDataException>(()=>session.RepackVerifiedWorkspace(path,At("wrong-check"),new string('B',64)),
            "wrong receipt before opening any target");
        Reject<ArgumentException>(()=>session.RepackVerifiedWorkspace(path,At("bad-check"),""),
            "empty workspace digest cannot become an unchecked copy");
        Require(!File.Exists(At("wrong-check")) && !File.Exists(At("bad-check")) && Stages().Length==prior,
            "mismatched check cannot leave a stage");
        foreach(bool stop in new[]{true,false})
        {
            using var cancel=new CancellationTokenSource();
            var unfinished=At(stop?"cancelled":"fault");
            bool seen=false,warning=false;
            string[] initial=Stages();
            var late=new OnLocalProgress(p=>
            {
                if(seen || p.Step!="回读压实工作区" || p.Count!=2)return;
                seen=true;
                Reject<IOException>(()=>WorkspaceFileGuard.Open(path,false),"source remains exclusive");
                Require(!File.Exists(unfinished),"chosen name remains unpublished during verification");
                string stage=Stages().Except(initial).Single();
                Reject<IOException>(()=>File.OpenRead(stage).Dispose(),"compact stage remains exclusive");
                if(stop)cancel.Cancel();
                else throw new IOException("simulated late failure");
            });
            try{session.RepackWorkspace(path,unfinished,cancel.Token,late);}
            catch(Exception error) when(stop?error is OperationCanceledException:error is IOException)
            {
                warning=error.Message.Contains("保留原件") && error.Message.Contains("未通过完整验证");
            }
            Require(seen && warning && !File.Exists(unfinished) &&
                new FileInfo(Stages().Except(initial).Single()).Length==compact,
                "only a partial file remains after late failure, even with a complete seal");
        }

        bool competed=false;
        string competitor=At("competitor");
        var race=new OnLocalProgress(p=>
        {
            if(competed || p.Step!="复核压实副本与原始工作区")return;
            Require(!File.Exists(competitor),"no public file before final identity checks");
            Sample("competitor","other data"u8);
            competed=true;
        });
        Reject<IOException>(()=>session.RepackVerifiedWorkspace(path,competitor,expected,progress:race),
            "concurrent destination never replaced");
        Require(competed && File.ReadAllBytes(competitor).AsSpan().SequenceEqual("other data"u8),"winner intact");
        prior=Stages().Length;
        var result=session.RepackWorkspace(path,target);
        var packedHash=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target)));
        Require(result==checkedLog with{TargetBytes=compact,TargetGeneration=1,TargetSha256=packedHash} &&
            File.ReadAllBytes(path).AsSpan().SequenceEqual(original),"verified result preserves source");
        string pinned=At("checked");
        var verified=session.RepackVerifiedWorkspace(path,pinned,expected.ToLowerInvariant());
        Require(verified==result && File.ReadAllBytes(pinned).SequenceEqual(File.ReadAllBytes(target)) &&
            Stages().Length==prior,"identical checked copy, no extra temporary files");
        var final=session.ValidateWorkspace(target);
        Require(final==checkedLog with{Generation=1,SourceBytes=compact},"independent validation of fresh file");
        using(var pin=WorkspaceFileGuard.Open(target,false))
        using(var log=new WorkspaceLog(pin.Stream,id,false))
        {
            var tree=new WorkspaceTree(catalog,log,()=>0);
            var actual=new byte[data.Length];
            var file=tree.Find(@"\maintenance.bin")!;
            Require(tree.Read(file,0,actual)==actual.Length && actual.AsSpan().SequenceEqual(data) &&
                file.Info is {Attributes:35,Creation:99,Access:100,Write:101,Change:102},"round-trip file bytes and metadata");
        }

        byte[] demo=File.ReadAllBytes(Session.DemoPath);
        Require(Convert.ToHexString(SHA256.HashData(demo))==demoHash,"demo unchanged");
        using(var synthetic=new Session(new BufferSource(demo),"synthetic","buffer"))
            Reject<NotSupportedException>(()=>synthetic.ValidateWorkspace(path),"non-image source");
        var old=session.Inspect(session.Layout.Single(),16);
        session.Read(old.Selection.Volumes.Single());
        Reject<InvalidOperationException>(()=>session.ValidateWorkspace(path),"historical source");
        Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(original),"all paths leave original untouched");
        Console.WriteLine($"PASS workspace maintenance: generation={generation}, {original.Length}->{compact}, 2 live blocks");
    }
}

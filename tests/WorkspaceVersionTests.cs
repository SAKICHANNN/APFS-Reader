using System.Security.Cryptography;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceVersionTests(string root)
    {
        int before=count;
        string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","version-"+Guid.NewGuid().ToString("N"))).FullName;
        string Work(string name)=>Path.Combine(dir,name+".apfswork");
        string source=Work("notes");
        static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        string Fixture(string name,ReadOnlySpan<byte> bytes)
        {
            string path=Work(name);
            using var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            f.Write(bytes);
            return path;
        }

        var seed=NativeImages.Create(Path.Combine(dir,"blank.apfs"),4,"Timeline");
        var choice=new DriveRequest{Images=[seed.Path],ExpectedContainer=seed.ContainerId,Volume=seed.VolumeId};
        using var session=Session.Image(seed.Path);
        var view=session.Inspect(session.Layout.Single());
        var catalog=session.Read(view.Selection.Volumes.Single());
        session.CheckSpace();
        string identity=session.WorkspaceIdentity();
        const string original=@"\Notes\Spring.bin",renamed=@"\Notes\Summer.bin";
        byte[] data=new byte[75009];
        new Random(73).NextBytes(data);
        var ends=new List<int>{4096};
        long position;
        using(var pin=WorkspaceFileGuard.Open(source,true))
        using(var log=new WorkspaceLog(pin.Stream,identity,true))
        {
            var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
            void Record()
            {
                Require(log.Generation==ends.Count,"sequential changes");
                ends.Add(checked((int)log.FileBytes));
            }
            tree.Create(@"\Notes",true,0);Record();
            var file=tree.Create(original,false,0);Record();
            tree.Write(file,0,data);Record();
            position=file.Info.Data!.Blocks[0].Offset;
            tree.Rename(file,renamed,false);Record();
            tree.Write(file,0,"later"u8);Record();
            tree.Delete(file);Record();
        }
        byte[] bytes=File.ReadAllBytes(source);
        var prior=WorkspaceHistory.Preview(choice,source);
        Require(prior.CurrentGeneration==6 && prior.Generation==5 && prior.SourceBytes==bytes.Length &&
            prior.SourceId==identity && prior.SourceSha256==Hash(bytes) && prior.TargetBytes==ends[5] &&
            prior.TargetSha256==Hash(bytes.AsSpan(0,ends[5])),"default is before the deletion");
        var version=WorkspaceHistory.Preview(choice,source,3);
        Require(version.CurrentGeneration==6 && version.Generation==3 && version.TargetBytes==ends[3] &&
            version.TargetSha256==Hash(bytes.AsSpan(0,ends[3])) && version.Blocks==2 && version.PayloadBytes==data.Length,
            "before the rename and overwrite");
        Require(prior.Changes==new WorkspaceChanges(1,new(renamed,data.Length),null,null) &&
            version.Changes==new WorkspaceChanges(1,new(original,data.Length),null,null),"names in each version");
        Require(Directory.GetFiles(dir).Length==2,"preview creates no files");

        string output=Work("restored");
        foreach(var request in new[]{choice with{Letter='X'},choice with{CreateWorkspace=true},
            choice with{Workspace=output},choice with{Snapshot=1},choice with{AllowPartial=true},
            choice with{Images=[source,output]},choice with{ResourceStreams=true},choice with{NativeTarget=source}})
            Reject<ArgumentException>(()=>WorkspaceHistory.Preview(request,source),"unrelated mount options");
        foreach(long n in new[]{0L,6L,long.MaxValue})
            Reject<ArgumentOutOfRangeException>(()=>WorkspaceHistory.Preview(choice,source,n),"no arbitrary boundary");
        foreach(var wrong in new[]{version with{SourceId=new string('C',64)},version with{CurrentGeneration=55},
            version with{Generation=2},version with{SourceBytes=1},version with{TargetBytes=4096},
            version with{SourceSha256=version.TargetSha256},version with{TargetSha256=version.SourceSha256},
            version with{Changes=null},version with{Blocks=20},version with{PayloadBytes=99}})
            Reject<InvalidDataException>(()=>WorkspaceHistory.SaveAs(choice,source,output,wrong),"preview must match exactly");
        Reject<IOException>(()=>WorkspaceHistory.SaveAs(choice,source,source,version),"no in-place restore");
        Reject<IOException>(()=>WorkspaceHistory.SaveAs(choice,source,Path.ChangeExtension(output,"apfs"),version),
            "no image destination");
        Reject<IOException>(()=>WorkspaceHistory.SaveAs(choice,source,output+":fork",version),"no alternate stream");
        using(var held=File.Open(source,FileMode.Open,FileAccess.Read,FileShare.None))
            Reject<IOException>(()=>WorkspaceHistory.Preview(choice,source),"must be closed");

        var one=Fixture("one",bytes.AsSpan(0,ends[1]));
        var interrupted=Fixture("interrupted",bytes.AsSpan(0,bytes.Length-10));
        var shifted=Fixture("shorter",bytes.AsSpan(0,ends[5]));
        Reject<WorkspaceHistoryUnavailable>(()=>WorkspaceHistory.Preview(choice,one),"no prior state");
        Reject<WorkspaceHistoryUnavailable>(()=>WorkspaceHistory.Preview(choice,interrupted,3),"interrupted recovery is separate");
        Reject<InvalidDataException>(()=>WorkspaceRecovery.Preview(choice,source,output),"clean history is separate");
        Reject<InvalidDataException>(()=>WorkspaceHistory.SaveAs(choice,shifted,output,version),"different current state");
        var corrupt=bytes.ToArray();
        corrupt[checked((int)position)+65]^=1;
        var damaged=Fixture("damaged",corrupt);
        Reject<InvalidDataException>(()=>WorkspaceHistory.Preview(choice,damaged,2),"superseded data after selection");
        Reject<InvalidDataException>(()=>WorkspaceHistory.Preview(choice,damaged,5),"superseded data before selection");
        Reject<OperationCanceledException>(()=>WorkspaceHistory.Preview(choice,source,3,new CancellationToken(true)),
            "cancel before inspection");
        Require(!File.Exists(output) && !Directory.EnumerateFiles(dir,"*.partial").Any(),"early errors create nothing");

        // Identical length, commit count and selected bytes can conceal a
        // different latest branch. Bind the review to the whole workspace.
        var branch=Fixture("other-branch",bytes.AsSpan(0,ends[4]));
        using(var pin=WorkspaceFileGuard.Open(branch,false))
        using(var log=new WorkspaceLog(pin.Stream,identity,false))
        {
            var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
            var file=tree.Find(renamed)!;
            tree.Write(file,0,"other"u8);
            tree.Delete(file);
        }
        var other=WorkspaceHistory.Preview(choice,branch,version.Generation);
        Require(other.SourceSha256!=version.SourceSha256 && other with{SourceSha256=version.SourceSha256}==version,
            "same size, prefix and generation fixture");
        Reject<InvalidDataException>(()=>WorkspaceHistory.SaveAs(choice,branch,output,version),
            "different whole-workspace digest");

        var delta=Work("delta");
        using(var pin=WorkspaceFileGuard.Open(delta,true))
        using(var log=new WorkspaceLog(pin.Stream,identity,true))
        {
            var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
            for(int i=0;i<20;i++)tree.Create(@"\"+new string('w',215)+i,true,0);
            log.Commit(log.Metadata!);
            tree.Create(@"\last",true,0);
        }
        var patch=WorkspaceHistory.Preview(choice,delta);
        var savedDelta=Work("saved-delta");
        WorkspaceHistory.SaveAs(choice,delta,savedDelta,patch);
        byte[] deltaBytes=File.ReadAllBytes(savedDelta);
        Require(deltaBytes.AsSpan(^8).SequenceEqual("COMMIT02"u8) &&
            File.ReadAllBytes(delta).AsSpan(0,deltaBytes.Length).SequenceEqual(deltaBytes) &&
            choice.MaintainWorkspace(savedDelta).Generation==21,"earlier delta is independently usable");

        Require(patch.Changes==new WorkspaceChanges(0,null,null,null),"later additions are not earlier names");
        var many=Work("changes");
        string longName=@"\"+new string('草',224)+"稿 📷.bin";
        long at;
        using(var pin=WorkspaceFileGuard.Open(many,true))
        using(var log=new WorkspaceLog(pin.Stream,identity,true))
        {
            var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
            var folder=tree.Create(@"\folder",true,0);
            var attr=tree.Create(@"\properties",false,0);
            var edit=tree.Create(longName,false,0);
            tree.Write(edit,0,data);
            var move=tree.Create(@"\move",false,0);
            var gone=tree.Create(@"\gone",false,0);
            tree.Write(gone,0,[1]);
            var keep=tree.Create(@"\unchanged",false,0);
            tree.Write(keep,0,data);
            at=log.Generation;
            tree.Basic(attr,uint.MaxValue,0,0,1,0);
            tree.Rename(move,@"\moved",false);
            tree.Write(edit,0,"later"u8);
            tree.Delete(gone);
            tree.Delete(folder);
        }
        Require(WorkspaceHistory.Preview(choice,many,at).Changes==new WorkspaceChanges(5,
            new(@"\gone",1),new(@"\move",0),new(longName,data.Length)),
            "removal, rename and same-size overwrite ahead of metadata, folder and unchanged rows");
        Require(WorkspaceHistory.Preview(choice,many).Changes==
            new WorkspaceChanges(1,new(@"\folder",null),null,null),"folder distinct from empty file");
        var moveOnly=Fixture("renamed",bytes.AsSpan(0,ends[4]));
        Require(WorkspaceHistory.Preview(choice,moveOnly).Changes==version.Changes,"earlier name before rename");
        Require(WorkspaceHistory.Preview(choice,shifted).Changes==prior.Changes,"earlier size at same path");

        using(var demo=Session.Demo())
        {
            var shown=demo.Inspect(demo.Layout.Single());
            var tree=demo.Read(shown.Selection.Volumes.Single());
            var review=demo.CheckSpace();
            Require(review.Consistent && !tree.NeedsAttention && !tree.Allocations.Complete &&
                tree.Allocations.Unchecked>0,"demo lacks allocation records required by recovery");
            Reject<InvalidDataException>(()=>WorkspaceRecovery.CheckSource(new DriveRequest{Demo=true},demo,default,null),
                "incomplete file allocation evidence blocks history and recovery");
        }

        void ReadBack(WorkspaceVersion select,string path,string name,byte[] contents)
        {
            var actual=WorkspaceHistory.SaveAs(choice,source,path,select);
            Require(actual==select && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes.AsSpan(0,(int)actual.TargetBytes)),
                "saved exact reviewed prefix");
            Require(choice.MaintainWorkspace(path).Generation==select.Generation,"ordinary verification accepts output");
            using var pin=WorkspaceFileGuard.Examine(path);
            using var log=new WorkspaceLog(pin.Stream,identity,false);
            var tree=new WorkspaceTree(catalog,log,()=>0);
            var file=tree.Find(name)!;
            var buffer=new byte[contents.Length];
            Require(file.Length==contents.Length && tree.Read(file,0,buffer)==contents.Length &&
                buffer.AsSpan().SequenceEqual(contents) && tree.Find(name==original?renamed:original)==null,
                "reopen and read the exact historical path and contents");
        }
        ReadBack(version,output,original,data);
        var changed=data.ToArray();
        "later"u8.CopyTo(changed);
        ReadBack(prior,Work("prior"),renamed,changed);
        Reject<IOException>(()=>WorkspaceHistory.SaveAs(choice,source,output,prior),"existing destination");
        Require(Hash(File.ReadAllBytes(output))==version.TargetSha256,"existing destination untouched");

        string stopped=Work("stopped");
        using var stop=new CancellationTokenSource();
        var cancel=new OnLocalProgress(p=>{if(p.Step=="准备发布已核对的恢复副本")stop.Cancel();});
        Reject<OperationCanceledException>(()=>WorkspaceHistory.SaveAs(choice,source,stopped,version,stop.Token,cancel),
            "cancel at publication");
        Require(!File.Exists(stopped) && Directory.GetFiles(dir,"*.partial").Length==1,"only incomplete stage remains");
        string race=Work("race");
        var occupy=new OnLocalProgress(p=>
        {
            if(p.Step=="复读原件并写入恢复副本" && !File.Exists(race))Fixture("race","unrelated"u8);
        });
        Reject<IOException>(()=>WorkspaceHistory.SaveAs(choice,source,race,version,progress:occupy),"destination race");
        Require(File.ReadAllBytes(race).AsSpan().SequenceEqual("unrelated"u8) &&
            Directory.GetFiles(dir,"*.partial").Length==2,"late collision preserved");
        Require(File.ReadAllBytes(source).AsSpan().SequenceEqual(bytes) &&
            choice.MaintainWorkspace(source).Generation==6,"the original remains intact");
        Require(Hash(File.ReadAllBytes(seed.Path))==seed.Sha256,"the original image remains intact");
        Console.WriteLine($"VERSION-INPUTS  {Path.GetFileName(dir)} {seed.Sha256} {Hash(bytes)} "+
            $"{Hash(File.ReadAllBytes(many))} {at}");
        Console.WriteLine($"PASS  {count-before} earlier workspace copy checks");
    }
}

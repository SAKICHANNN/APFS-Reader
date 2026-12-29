using System.Security.Cryptography;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LocalDriveTests(string root)
    {
        int before=count;
        string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","local-drive-"+Guid.NewGuid().ToString("N"))).FullName;
        string Work(string name)=>Path.Combine(dir,name+".apfswork");
        static string Hash(string file)
        {
            using var input=File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(input));
        }
        static void Compete(string file)
        {
            using var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            output.Write("other contents"u8);
        }
        static void Kept(string file)=>Require(File.ReadAllBytes(file).AsSpan().SequenceEqual("other contents"u8),
            "other file unchanged");
        string workspace=Work("Studio 1");
        string path=LocalDrives.StarterPath(workspace);
        Require(path==Path.Combine(dir,"Studio 1.starter.apfs") &&
            LocalDrives.StarterPath(Work("café.2").Replace(".apfswork",".APFSWORK"))==
            Path.Combine(dir,"café.2.starter.apfs"),"deterministic companion name");
        foreach(string bad in new[]{"studio.apfswork",path,workspace+":other",Path.Combine(dir,"..","also.apfswork")})
            Reject<IOException>(()=>LocalDrives.StarterPath(bad),"ambiguous drive location");
        var room=LocalDrives.CheckSpace(workspace);
        Require(room is {CanCreate:true,InitialFreeBytes:>0 and <=LocalDrives.CapacityBytes} &&
            room.InitialFreeBytes<room.HostFreeBytes,"non-writing space estimate for this folder");
        LocalDrives.Preview(workspace);
        Reject<OperationCanceledException>(()=>LocalDrives.Create(workspace,cancel:new(true)),"pre-cancel");
        Reject<ArgumentException>(()=>LocalDrives.Create(workspace,"bad/label"),"invalid label");
        Require(!Directory.EnumerateFileSystemEntries(dir).Any(),"preview, invalid label and cancellation left no names");
        var result=LocalDrives.Create(workspace,"Studio 1");
        var starter=result.Starter;
        Require(result.Workspace==workspace && starter.Path==path && starter.Label=="Studio 1" &&
            starter is {Files:0,Folders:0,DataBytes:0,Bytes:4194304} && Hash(path)==starter.Sha256 &&
            new FileInfo(workspace).Length==4096 && Hash(workspace)==result.InitialWorkspaceSha256 &&
            Directory.EnumerateFileSystemEntries(dir).Count()==2,"both new files match exactly");
        Reject<IOException>(()=>LocalDrives.Create(workspace),"refuse reuse");
        using(var session=Session.Image(path))
        {
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            session.CheckSpace();
            var check=session.ValidateWorkspaceWithDigest(workspace);
            Require(check.SourceId==session.WorkspaceIdentity() && check.SourceBytes==4096 &&
                check.Generation==0 && check.WorkspaceSha256==result.InitialWorkspaceSha256 &&
                !catalog.NeedsAttention && catalog.Root.Children.Count==0,"independent complete reread");
        }
        string old=Work("taken"),taken=LocalDrives.StarterPath(Work("existing"));
        Compete(old);
        Compete(taken);
        Reject<IOException>(()=>LocalDrives.CheckSpace(old),"occupied journal rejects space check");
        Reject<IOException>(()=>LocalDrives.CheckSpace(Work("existing")),"occupied starter rejects space check");
        Reject<IOException>(()=>LocalDrives.Create(old),"occupied journal");
        Reject<IOException>(()=>LocalDrives.Create(Work("existing")),"occupied starter");
        Kept(old);
        Kept(taken);
        Require(!File.Exists(LocalDrives.StarterPath(old)) && !File.Exists(Work("existing")),
            "preflight refused both occupied names before writes");

        using var stop=new CancellationTokenSource();
        var canceled=Work("canceled");
        var partial=new OnLocalProgress(p=>{if(p.Step=="Checking the new workspace")stop.Cancel();});
        Reject<OperationCanceledException>(()=>LocalDrives.Create(canceled,cancel:stop.Token,progress:partial),
            "cancellation before workspace publication");
        Require(stop.IsCancellationRequested && !File.Exists(canceled) && File.Exists(LocalDrives.StarterPath(canceled)) &&
            Directory.EnumerateFiles(dir,"*.partial").Count()==1,"interrupted journal is not visible under its final name");

        var raced=Work("raced");
        var competing=new OnLocalProgress(p=>{if(p.Step=="Checking the new workspace")Compete(raced);});
        Reject<IOException>(()=>LocalDrives.Create(raced,progress:competing),"non-replacing workspace publication");
        Kept(raced);
        Require(Directory.EnumerateFiles(dir,"*.partial").Count()==2 && Hash(path)==starter.Sha256 &&
            Hash(workspace)==result.InitialWorkspaceSha256,"all failed attempts isolated from the first pair");
        MountRuntime.Prepare();
        CheckLocalConnection(result);
        EarlierDeletedFile(Work("Past"));
        Console.WriteLine($"PASS  {count-before} local drive checks");
    }
}

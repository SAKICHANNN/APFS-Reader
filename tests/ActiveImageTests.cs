using System.Text.Json;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ActiveImageTests(string root)
    {
        int before=count;
        CycleCases.ActiveImages(root);
        Console.WriteLine($"PASS  {count-before} verified staged volume checks");
    }

    static partial class CycleCases
    {
        internal static void ActiveImages(string root)
        {
            string project=Environment.CurrentDirectory;
            Require(root=="artifacts" && DriverLabLocation.Allowed(project) &&
                typeof(Suite).Assembly.Location.StartsWith(Path.Combine(project,"tests","bin")+
                Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"own checkout only");
            using var art=new InputPath(Path.Combine(project,root));
            using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
            string folder=Path.Combine(scratch.Folder,"fresh-apfs-"+Guid.NewGuid().ToString("N"));
            if(!CreateCycleDirectory(folder,0))throw new IOException("New directory required.");
            using var pin=new InputPath(folder);
            Console.WriteLine("FRESH  "+Path.GetFileName(folder));
            string PathOf(string name)=>Path.Combine(folder,name);

            static void Expect(Action act,string message)
            {
                bool refused=false;
                try{act();}
                catch(Exception e) when(e is IOException or InvalidDataException or InvalidOperationException
                    or WorkspaceRefused or UnauthorizedAccessException){refused=true;}
                Require(refused,message);
            }
            void Receipt(string path,string sha,params (string Path,byte[] Data)[] items)
            {
                Require(Hash(File.ReadAllBytes(path))==sha,"readback from final NTFS name");
                var row=new {Image=Path.GetFileName(path),SHA256=sha,
                    Files=items.Select(i=>new {OriginalPath=i.Path,Size=i.Data.Length,SHA256=Hash(i.Data)})};
                using var stream=new FileStream(path+".json",FileMode.CreateNew);
                JsonSerializer.Serialize(stream,row);
                stream.Flush(true);
            }
            var seed=NativeImages.Create(PathOf("blank.apfs"),4,"测试 · Résumé");
            string path=PathOf("active.apfs"),logPath=PathOf("activity.apfswork");
            using var session=Session.Image(seed.Path);
            var view=session.Inspect(session.Layout.Single());
            var c=session.Read(view.Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"origin allocation");
            string identity=session.WorkspaceIdentity();
            var original=ActiveImage.Blank(session);
            var payload=Enumerable.Range(0,13845).Select(i=>(byte)(i%233)).ToArray();
            var less=payload[..4600];
            string contentHash;
            using(var guard=WorkspaceFileGuard.Open(logPath,true))
            using(var log=new WorkspaceLog(guard.Stream,identity,true))
            {
                var tree=new WorkspaceTree(c,log,guard.AvailableBytes);
                Expect(()=>_ =new LabLiveCycle(original,session,tree,guard,original),"duplicate destination identity");
                using var image=new ActiveImage(path,session,tree,guard);
                Require(image.State is {Xid:1,Generation:0} && !File.Exists(path) &&
                    image.ContainerId!=seed.ContainerId && image.Volume!=seed.VolumeId,"independent hidden stage");
                var first=image.State;
                image.Flush(false);
                Require(image.State==first,"empty flush");
                tree.Create(@"\测试",true,0);
                var f=tree.Create(@"\测试\report.txt",false,0);
                tree.Write(f,0,payload);
                image.Flush(false);
                Require(image.State.Xid==2 && image.State.Generation==tree.Generation,"first file barrier");
                tree.Rename(f,@"\测试\草稿.txt",false);
                tree.Resize(f,less.Length);
                image.Flush(false);
                var saved=image.State;
                Require(saved.Xid==3 && saved.Generation==tree.Generation && !File.Exists(path),"rename and truncate");
                f.DeletePending=true;
                image.Flush(false);
                Require(image.State==saved,"pending delete is not yet committed");
                var obsolete=tree.Create(@"\old.bin",false,0);
                image.Flush(false);
                Require(image.State.Xid==4 && image.State.Generation==tree.Generation,
                    "durable directory retains pending entry across concurrent edits");
                f.DeletePending=false;
                tree.Delete(obsolete);
                tree.Write(f,0,less);
                image.Flush(true);
                contentHash=image.State.Sha256;
                Require(image.State.Xid==5 && image.State.Generation==tree.Generation && !File.Exists(path),
                    "idle drain alone cannot publish");
                image.Commit();
                Require(File.Exists(path),"published only after commit");
                Expect(image.Commit,"one commit only");
            }
            Receipt(path,contentHash,("/测试/草稿.txt",less));
            using(var result=Session.Image(path))
            {
                var actual=result.Inspect(result.Layout.Single());
                var catalog=result.Read(actual.Selection.Volumes.Single());
                var file=catalog.Root.Descendants().Single(e=>!e.IsFolder);
                var read=new byte[file.Length];
                catalog.Read(file,0,read);
                Require(actual.Container.Latest.Xid==5 && catalog.Volume.Uuid!=seed.VolumeId &&
                    file.Name=="草稿.txt" && read.SequenceEqual(less) && result.CheckSpace().Consistent,
                    "final APFS file content and allocation");
            }
            using(var guard=WorkspaceFileGuard.Open(logPath,false))
            using(var log=new WorkspaceLog(guard.Stream,identity,false))
            {
                WorkspaceTree Replay()=>new(c,log,guard.AvailableBytes);
                string retry=PathOf("resume.apfs");
                using(var resumed=new ActiveImage(retry,session,Replay(),guard))
                {
                    Require(resumed.State.Xid==2 && resumed.State.Generation==log.Generation &&
                        !File.Exists(retry),"accepted exact replay before serving");
                    resumed.Flush(true);
                    resumed.Commit();
                    contentHash=resumed.State.Sha256;
                }
                Receipt(retry,contentHash,("/测试/草稿.txt",less));

                string early=PathOf("early.apfs");
                using(var interrupted=new ActiveImage(early,session,Replay(),guard))
                {
                    interrupted.Flush(false);
                    Expect(interrupted.Commit,"must drain first");
                    Expect(()=>interrupted.Flush(true),"failed stage terminal");
                }
                Require(!File.Exists(early),"early commit never exposed");
                string stale=PathOf("stale.apfs");
                var tree=Replay();
                using(var interrupted=new ActiveImage(stale,session,tree,guard))
                {
                    interrupted.Flush(true);
                    tree.Create(@"\changed.txt",false,0);
                    Expect(interrupted.Commit,"journal changed after final publication barrier");
                }
                Require(!File.Exists(stale),"stale commit never exposed");
                string conflict=PathOf("race.apfs");
                using(var collision=new ActiveImage(conflict,session,Replay(),guard))
                {
                    collision.Flush(true);
                    using(var other=new FileStream(conflict,FileMode.CreateNew))other.Write(payload);
                    Expect(collision.Commit,"another file arrived before final rename");
                }
                Require(File.ReadAllBytes(conflict).SequenceEqual(payload),"no replacement or deletion");
                string pending=PathOf("pending.apfs");
                var queued=Replay();
                using(var proposal=new ActiveImage(pending,session,queued,guard))
                {
                    queued.Find(@"\changed.txt")!.DeletePending=true;
                    Expect(()=>proposal.Flush(true),"final drain rejects pending deletion");
                    Expect(proposal.Commit,"cannot publish after failed barrier");
                }
                Require(!File.Exists(pending),"pending delete never published");
            }
            Require(identity==session.WorkspaceIdentity(),"source unchanged after every attempt");
            Receipt(seed.Path,LabCycle.BlankSha256(original));
        }
    }
}

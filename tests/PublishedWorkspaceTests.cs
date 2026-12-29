using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void PublishedWorkspaceTests()
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() && File.Exists(Path.Combine(root,"tests","Apfs.Tests.csproj")) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(root,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local published workspace tests");
        using var art=new InputPath(Path.Combine(root,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        Console.WriteLine("PUBLICATION  "+folder.Folder);
        CycleCases.PublishedWorkspace(folder.Folder);
        Console.WriteLine($"PASS  {count-before} published workspace save checks");
    }

    static partial class CycleCases
    {
        internal static void PublishedWorkspace(string dir)
        {
            string At(string name)=>Path.Combine(dir,name);
            string source=At("earlier.apfs"),journal=At("pending.apfswork");
            static void New(string file,byte[] data)
            {
                using var f=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                f.Write(data);
                f.Flush(true);
            }
            static string FileHash(string file)
            {
                using var f=File.OpenRead(file);
                return Convert.ToHexString(SHA256.HashData(f));
            }
            var origin=VolumeOrigin.Fixture(4);
            ulong t=origin.Created;
            var bytes=new byte[2*65536+105];
            new Random(2601).NextBytes(bytes);
            var directory=new VolumeRevision(77,2,"资料",null,t,t+100,t+300,t+200);
            var file=directory with{Id=18,Parent=77,Name="图像.bin",Data=bytes};
            var retained=directory with{Id=29,Name="same.bin",Data=new byte[]{1,8,2,5}};
            var removed=retained with{Id=301,Name="temp.bin"};
            var prior=VolumeTransaction.StartVolume(origin,[directory,file,retained,removed],t+8000);
            for(int xid=3;xid<=9;xid++)
                prior=prior.Next([directory,file,retained],t+8000+(ulong)xid*100);
            New(source,prior.Snapshot(PublicationStage.Clean));
            var sourceHash=FileHash(source);
            var plan=NativeVolumes.InspectPrevious(source,sourceHash);
            Require(plan.Xid==9 && plan.NeedsHistoryKey,"published prior beyond the first rotation");
            string MakeWorkspace(string work,byte marker,out long generation)
            {
                using var session=Session.Image(source);
                var view=session.Inspect(session.Layout.Single());
                var catalog=session.Read(view.Selection.Volumes.Single());
                Require(session.CheckSpace().Consistent,"complete input allocation");
                using var pin=WorkspaceFileGuard.Open(work,true);
                using var log=new WorkspaceLog(pin.Stream,session.WorkspaceIdentity(),true);
                var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
                log.StartFingerprint();
                var status=new DriveStatus{
                    SessionId=Guid.NewGuid(),Letter='T',HostPid=Environment.ProcessId,StartedUtc=DateTimeOffset.UtcNow,
                    SourceKind="image",SourceName=Path.GetFileName(source),VolumeName=origin.Label,
                    ContainerId=origin.Container,VolumeId=origin.Volume,VolumeSerialNumber=123,VolumeXid=9,
                    Checkpoint=9,Partition=1,Capacity=catalog.Capacity,ReadOnly=false,
                    PublishedWorkspace=ReopenSource.PublicationProfile(session),
                    WorkspaceName=Path.GetFileName(work),WorkspaceFreeBytes=16L<<20,WorkspaceBytes=log.FileBytes
                };
                var live=new DriveSave(source,work,log.SourceIdentity);
                Require(status.PublishedWorkspace && NativeImages.CanDetachAndSave(status),"offer current publication");
                live.CheckSource(status,session,tree,pin);
                // A 4096 or 16384 MiB receipt is now eligible in principle, but this
                // small held image must still reject a changed capacity.
                foreach(int mib in new[]{4096,16384})
                {
                    var wide=status with{Capacity=(long)mib<<20};
                    Require(NativeImages.CanDetachAndSave(wide),"wide published workspace eligible");
                    Reject<IOException>(()=>live.CheckSource(wide,session,tree,pin),"not the held wide source");
                }
                foreach(var bad in new[]{
                    status with{PublishedWorkspace=false},status with{Checkpoint=8},status with{VolumeXid=8},
                    status with{Snapshot=1},status with{ReadOnly=true},status with{Capacity=4095L<<20},
                    status with{Capacity=4097L<<20},status with{Capacity=16383L<<20},
                    status with{Capacity=16385L<<20},status with{Capacity=65536L<<20},
                    status with{SourceKind="device"},status with{Checkpoint=1,VolumeXid=1}})
                {
                    Require(!NativeImages.CanDetachAndSave(bad),"no ambiguous or downgraded save offer");
                    Reject<IOException>(()=>live.CheckSource(bad,session,tree,pin),"ineligible source");
                }
                Reject<IOException>(()=>live.CheckSource(status with{Checkpoint=1,VolumeXid=1,PublishedWorkspace=false},
                    session,tree,pin),"cannot present a rotating volume as a seed");
                Require(!DriveController.SameDrive(status,status with{PublishedWorkspace=false}),
                    "save profile bound to the Windows session");
                tree.Rename(tree.Find(@"\资料")!,@"\输出",false);
                var modified=tree.Find(@"\输出\图像.bin")!;
                tree.Write(modified,65533,new byte[]{4,3,2,marker,0});
                tree.Delete(tree.Find(@"\same.bin")!);
                tree.Create(@"\empty",true,0);
                tree.Write(tree.Create(@"\完成.txt",false,0),0,[1,2,3]);
                generation=tree.Generation;
                Require(generation>0 && log.RecoveredTailBytes==0 && log.Fingerprint is {Length:64},"durable edits");
                return log.Fingerprint!;
            }
            string digest=MakeWorkspace(journal,8,out long changed);
            Require(FileHash(journal)==digest,"external log hash");
            var verify=new DriveRequest{Images=[source],Volume=origin.Volume,ExpectedContainer=origin.Container,
                ExpectedVolumeXid=9,Checkpoint=9,Partition=1};
            Require(verify.MaintainWorkspace(journal,measureDigest:true).WorkspaceSha256==digest,
                "offline measured digest matches an independent publication receipt");
            Reject<ArgumentException>(()=>verify.MaintainWorkspace(journal,At("unused.apfswork"),measureDigest:true),
                "cannot confuse compact result and source measurement");
            string target=At("salvaged.apfs");
            var saved=NativeImages.Save(source,journal,target,expectedWorkspace:digest);
            Console.WriteLine($"SOURCE  {sourceHash}   RECEIPT  {saved.SourceSha256}");
            Require(saved.SourceSha256!=null && Convert.FromHexString(saved.SourceSha256).AsSpan()
                .SequenceEqual(Convert.FromHexString(sourceHash)),"source digest in receipt");
            Require(saved.WorkspaceSha256==digest && saved.Generation==changed,"workspace digest and generation");
            Require(saved.Files==2 && saved.Folders==2 && saved.DataBytes==bytes.Length+3,"exact counts and bytes");
            Require(saved.Sha256==FileHash(target) && saved.VolumeId!=origin.Volume && saved.ContainerId!=origin.Container,
                "detached result has new independent identities and digest");
            using(var session=Session.Image(target))
            {
                var view=session.Inspect(session.Layout.Single());
                var catalog=session.Read(view.Selection.Volumes.Single());
                Require(view.Container.Latest.Xid==1 && catalog.Volume.Xid==1 && !catalog.NeedsAttention &&
                    session.CheckSpace() is {Complete:true,Consistent:true,BlockedStreams:0},"saved volume is independent");
                var items=catalog.Root.Descendants().ToDictionary(e=>e.Name);
                Require(items.Count==4 && items["empty"].IsFolder && items["完成.txt"].Length==3 &&
                    items["图像.bin"].Parent==items["输出"],"renames, deletions, empty folder and creations");
                var read=new byte[bytes.Length];
                catalog.Read(items["图像.bin"],0,read);
                new byte[]{4,3,2,8,0}.CopyTo(bytes,65533);
                Require(read.AsSpan().SequenceEqual(bytes),"changed pages plus inherited tail");
                catalog.Verify(true);
            }
            string other=At("other.apfswork");
            string alternate=MakeWorkspace(other,9,out long same);
            Require(alternate!=digest && changed==same,"same generation with a different full history");
            string bad=At("blocked.apfs");
            Reject<InvalidDataException>(()=>NativeImages.Save(source,other,bad,expectedWorkspace:digest),"wrong receipt");
            Reject<InvalidDataException>(()=>NativeImages.Save(source,journal,bad),"missing receipt for old publication");
            string tail=At("torn.apfswork");
            New(tail,[.. File.ReadAllBytes(journal),241]);
            Reject<InvalidDataException>(()=>NativeImages.Save(source,tail,bad,expectedWorkspace:FileHash(tail)),"torn tail");
            Reject<IOException>(()=>NativeImages.Save(source,journal,target,expectedWorkspace:digest),"existing target");
            Reject<OperationCanceledException>(()=>NativeImages.Save(source,journal,bad,cancel:new(true),
                expectedWorkspace:digest),"cancelled output");
            Require(!File.Exists(bad) && FileHash(journal)==digest && FileHash(source)==sourceHash &&
                FileHash(target)==saved.Sha256 && FileHash(other)==alternate &&
                Directory.GetFiles(dir).Length==5,"all originals and result intact");
        }
    }
}

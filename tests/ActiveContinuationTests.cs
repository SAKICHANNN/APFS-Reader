using System.Text.Json;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ActiveContinuationTests()
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() && File.Exists(Path.Combine(root,"tests","Apfs.Tests.csproj")) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(root,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local active continuation tests");
        using var art=new InputPath(Path.Combine(root,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        Console.WriteLine("ACTIVE CONTINUATION  "+folder.Folder);
        CycleCases.ActiveContinuation(folder.Folder);
        Console.WriteLine($"PASS  {count-before} verified active continuation checks");
    }

    static partial class CycleCases
    {
        internal static void ActiveContinuation(string folder)
        {
            string PathFor(string file)=>Path.Combine(folder,file+".apfs");
            static void WriteNew(string path,byte[] bytes)
            {
                using var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                f.Write(bytes);
                f.Flush(true);
            }
            var origin=VolumeOrigin.Fixture(4);
            ulong t=origin.Created;
            var body=new byte[65537];
            new Random(8907).NextBytes(body);
            var nested=new VolumeRevision(18,75,"原始.bin",body,t,t+100,t+200,t+300);
            var folderRow=nested with{Id=75,Parent=2,Name="资料",Data=null};
            var keep=nested with{Id=23,Parent=2,Name="same",Data=[5,2,7]};
            var old=keep with{Id=211,Name="gone"};
            var prior=VolumeTransaction.StartVolume(origin,[nested,folderRow,keep,old],t+12000)
                .Next([nested,folderRow,keep],t+23400);
            byte[] bytes=prior.Snapshot(PublicationStage.Clean);
            string source=PathFor("original"),sha=Hash(bytes),dest=PathFor("output");
            WriteNew(source,bytes);
            var plan=NativeVolumes.InspectPrevious(source,sha);
            var proof=plan.Previous.Expected;
            var request=NativeVolumes.ContinuationRequest(plan,dest,'T');
            Require(plan.CanReplayHistory && request.Images.SequenceEqual([source]) &&
                request.Previous is {PreserveHistory:true} && request.Checkpoint==3 &&
                request.ExpectedContainer==origin.Container && request.Volume==origin.Volume,
                "continuation binds the original file and identity");
            NativeVolumes.PreviewContinuation(plan,dest);
            Reject<ArgumentException>(()=>NativeVolumes.PreviewContinuation(plan,source),"no source alias");
            var incoming=JsonSerializer.Deserialize<DriveRequest>(JsonSerializer.Serialize(request))!.Validate(true);
            Require(incoming.Previous==request.Previous && incoming.Images.Single()==source,"worker wire identity");
            foreach(var invalid in new[]{
                request with{ExpectedVolumeXid=2},request with{Checkpoint=2},request with{Volume=Guid.NewGuid()},
                request with{ExpectedContainer=Guid.NewGuid()},request with{NativeBaseSha256=new string('A',64)},
                request with{Images=[PathFor("another")]},request with{CreateWorkspace=false},
                request with{Workspace=PathFor("different")+".apfswork"},request with{Previous=plan.Previous},
                request with{Previous=null},request with{Previous=request.Previous! with{Expected=proof with{Xid=4}}},
                request with{HistoryBytes=null},request with{HistoryBytes=192L<<20},
                request with{Previous=request.Previous! with{Expected=proof with{Bytes=16L<<20}}},
                request with{Previous=request.Previous! with{Expected=proof with{Bytes=192L<<20}}}
            })Reject<ArgumentException>(()=>invalid.Validate(true),"tampered continuation request");
            using var lease=ReopenSource.Open(source,proof);
            var history=lease.PrepareContinuation();
            using var session=Session.Image(source);
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent && history.NextObjectId==212,"retired ID retained");
            string binding=session.WorkspaceIdentity();
            Require(binding.Length==64,"full workspace binding");
            var status=new DriveStatus{
                SessionId=Guid.NewGuid(),Letter='T',HostPid=Environment.ProcessId,StartedUtc=DateTimeOffset.UtcNow,
                SourceKind="image",SourceName=Path.GetFileName(source),VolumeName=origin.Label,
                ContainerId=origin.Container,VolumeId=origin.Volume,VolumeSerialNumber=123,VolumeXid=3,
                Checkpoint=3,Partition=1,Capacity=bytes.Length,ReadOnly=false,NativePreviousSha256=sha,NativeHistoryStartXid=3,
                WorkspaceGeneration=0,WorkspaceBytes=4096,WorkspaceFreeBytes=20L<<20
            };
            void Run(string target,Action<ActiveImage,WorkspaceTree,WorkspaceLog> action)
            {
                using var pin=WorkspaceFileGuard.Open(NativeVolumes.WorkspacePath(target),true);
                using var log=new WorkspaceLog(pin.Stream,binding,true);
                var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
                using var image=new ActiveImage(target,session,tree,pin,history,default);
                Require(image.State is {Xid:3,Generation:0} && image.State.Sha256==sha &&
                    !File.Exists(target) && image.Volume==origin.Volume && image.ContainerId==origin.Container,
                    "stage before activation");
                action(image,tree,log);
            }
            DriveStatus Describe(ActiveImage image,WorkspaceTree tree,WorkspaceLog log,bool done)=>
                NativeVolumes.Describe(status with{
                    WorkspaceName=NativeVolumes.WorkspacePath(image.Name),
                    WorkspaceBytes=log.FileBytes,WorkspaceGeneration=log.Generation,WorkspaceSha256=done?log.Fingerprint:null
                },image,tree,done);

            string idle=PathFor("idle");
            Run(idle,(image,tree,log)=>
            {
                image.Flush(false);
                image.Flush(true);
                var closed=Describe(image,tree,log,true);
                Require(closed.NativeSha256==sha && closed.NativeXid==3 && closed.NativeGeneration==0 &&
                    !NativeVolumes.Valid(closed with{NativeSha256=new string('B',64)},true),"idle receipt");
                image.Commit();
            });
            Require(File.ReadAllBytes(idle).AsSpan().SequenceEqual(bytes),"zero edits preserve *every* source byte");
            DriveStatus? receipt=null;
            Run(dest,(image,tree,log)=>
            {
                var ready=Describe(image,tree,log,false);
                Require(NativeVolumes.Ready(request,ready),"manager accepts correct predecessor");
                foreach(var bad in new[]{
                    ready with{NativeHistoryStartXid=null},ready with{NativeHistoryStartXid=2},
                    ready with{NativePreviousSha256=new string('F',64)},ready with{SourceName="other.apfs"},
                    ready with{NativeVolumeId=Guid.NewGuid()},ready with{NativeContainerId=Guid.NewGuid()},
                    ready with{NativeXid=4},ready with{Checkpoint=2},ready with{VolumeXid=4},
                    ready with{WorkspaceBytes=8192},ready with{NativePreviousSha256=null}
                })Require(!NativeVolumes.Ready(request,bad),"do not accept a different history or mode");
                var child=tree.Find(@"\资料\原始.bin")!;
                var parent=tree.Find(@"\资料")!;
                var same=tree.Find(@"\same")!;
                Require(child.Body.Source!.ObjectId==18 && tree.AdmissionSpace!.Value.RemainingBytes==
                    NativeVolumes.CapacityBytes(4)-21*4096,"original files charged with tails and names");
                child.DeletePending=true;
                image.Flush(false);
                Require(image.State.Xid==3,"reversible source disposition");
                child.DeletePending=false;
                tree.Rename(parent,@"\项目",false);
                tree.Rename(child,@"\项目\改名.bin",false);
                tree.Write(child,65534,new byte[]{9,8,7,6});
                image.Flush(false);
                Require(image.State.Xid==4 && image.State.Generation==tree.Generation,"original file flush");
                tree.Delete(same);
                var replacement=tree.Create(@"\same",false,0);
                tree.Write(replacement,0,new byte[]{3,2,1});
                image.Flush(false);
                Require(image.State.Xid==5 && !File.Exists(dest),"second flush hidden");
                var moved=tree.Create(@"\项目\new",false,0);
                tree.Write(moved,0,[7]);
                tree.Resize(child,65536);
                image.Flush(true);
                receipt=Describe(image,tree,log,true);
                Require(receipt.NativeXid==6 && receipt.NativeSha256!=sha && NativeVolumes.Same(ready,receipt) &&
                    !NativeVolumes.Valid(receipt with{NativeSha256=sha},true) &&
                    !NativeVolumes.Same(ready,receipt with{NativePreviousSha256=new string('E',64)}),
                    "edited receipt binds both versions");
                image.Commit();
            });
            var next=proof with{Xid=6,Sha256=receipt!.NativeSha256!};
            using(var result=ReopenSource.Open(dest,next))
            {
                var entries=result.Catalog.Root.Descendants().ToDictionary(e=>e.Name);
                var data=new byte[65536];
                result.Catalog.Read(entries["改名.bin"],0,data);
                Require(entries.Count==4 && entries["项目"].ObjectId==75 && entries["改名.bin"].ObjectId==18 &&
                    entries["same"].ObjectId==212 && entries["new"].ObjectId==213 &&
                    data[..65534].AsSpan().SequenceEqual(body.AsSpan(0,65534)) &&
                    data[65534]==9 && data[65535]==8,"retained source IDs, fresh ID allocation and exact content");
                var cont=result.PrepareContinuation();
                Require(cont.NextObjectId==214 && cont.Predecessor.Generation==6,"reconstruct mixed native edits");
            }
            // A new target can appear after the file system is drained.
            // Preserve it, preserve the original, and withhold any receipt.
            string clash=PathFor("conflict");
            Run(clash,(image,tree,log)=>
            {
                tree.Create(@"\note",false,0);
                image.Flush(true);
                WriteNew(clash,[8,9]);
                Reject<IOException>(image.Commit,"no replacement after late race");
            });
            Require(File.ReadAllBytes(clash).SequenceEqual(new byte[]{8,9}),"race winner retained");
            string changing=PathFor("changed");
            Run(changing,(image,tree,log)=>
            {
                image.Flush(true);
                tree.Delete(tree.Find(@"\same")!);
                Reject<InvalidDataException>(image.Commit,"journal changed after drain");
            });
            Require(!File.Exists(changing),"stale native stage withheld");
            // Publication failed after the last change was durably recorded.
            // Recovery must see the final journal rather than the stale stage.
            string pending=NativeVolumes.WorkspacePath(changing);
            string finalLog=Hash(File.ReadAllBytes(pending));
            var rescued=NativeImages.Save(source,pending,PathFor("recovered"),expectedWorkspace:finalLog);
            using(var backup=Session.Image(rescued.Path))
            {
                var clean=backup.Inspect(backup.Layout.Single());
                var stable=backup.Read(clean.Selection.Volumes.Single());
                var visible=stable.Root.Descendants().ToDictionary(x=>x.Name);
                Require(backup.CheckSpace().Consistent && rescued.Files==1 && rescued.Folders==1 &&
                    visible.Count==2 && !visible.ContainsKey("same") &&
                    visible["原始.bin"].Parent==visible["资料"] && clean.Container.Latest.Xid==1,
                    "recover post-drain edit from committed journal");
                var buffer=new byte[body.Length];
                stable.Read(visible["原始.bin"],0,buffer);
                Require(buffer.AsSpan().SequenceEqual(body) && Hash(File.ReadAllBytes(pending))==finalLog &&
                    !File.Exists(changing),"inherited content exact, neither journal nor withheld target replaced");
            }
            string invalidated=PathFor("invalid");
            Run(invalidated,(image,tree,log)=>
            {
                tree.Rename(tree.Find(@"\same")!,@"\renamed",false);
                image.Flush(true);
                lease.Dispose();
                Reject<ObjectDisposedException>(image.Commit,"source lease lost before commit");
            });
            Require(!File.Exists(invalidated) && session.WorkspaceIdentity()==binding &&
                File.ReadAllBytes(source).AsSpan().SequenceEqual(bytes),"all failures preserve predecessor");
        }
    }
}

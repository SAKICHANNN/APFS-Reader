using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Node=Apfs.Mount.WorkspaceTree.Node;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabLiveCycleTests(string root)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((root=="artifacts" || root==artifacts) && typeof(Suite).Assembly.Location.StartsWith(
            Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "local live cycle lab runner only");
        using var art=new InputPath(artifacts);
        string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
        using var pin=new InputPath(scratch);
        string folder=CycleCases.CreateWorkspaceDirectory();
        using var work=new InputPath(folder);
        Console.WriteLine("LIVE CYCLE  "+folder);
        CycleCases.Live(folder,4);
        CycleCases.Live(folder,16);
        Console.WriteLine($"PASS  {count-before} live workspace checkpoint checks");
    }

    static partial class CycleCases
    {
        // The test never mounts. Every operation uses the same tree and an
        // exclusive journal. Simulate the dispatcher lock and independent
        // durable readback with a byte-accurate replay into a private array.
        internal static void Live(string folder,int mib)
        {
            var seed=NativeImages.Create(Path.Combine(folder,$"base-{mib}.apfs"),mib,"持续保存 · Café");
            using var session=Session.Image(seed.Path);
            var view=session.Inspect(session.Layout.Single());
            var c=session.Read(view.Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"live source allocation");
            var origin=new LabCycleOrigin(mib,seed.ContainerId,seed.VolumeId,seed.Label,c.Root.Inode!.Created.Word);
            string source=session.WorkspaceIdentity();
            WorkspaceFileGuard NewGuard()=>
                WorkspaceFileGuard.Open(Path.Combine(folder,Guid.NewGuid().ToString("N")+".apfswork"),true);
            using var guard=NewGuard();
            using var log=new WorkspaceLog(guard.Stream,source,true);
            var tree=new WorkspaceTree(c,log,()=>1L<<30);
            var dispatch=new object();
            lock(dispatch)
            {
                using var other=NewGuard();
                Reject<InvalidDataException>(()=>new LabLiveCycle(origin,session,tree,other),"foreign handle");
                Reject<InvalidDataException>(()=>new LabLiveCycle(origin with{Created=origin.Created+1},session,tree,guard),
                    "wrong canonical blank");
                var live=new LabLiveCycle(origin,session,tree,guard);
                Require(live.Current==null && live.Generation==0 && live.Prepare()==null && live.Prepare()==null,
                    "no checkpoint on clean startup");
                var bytes=new byte[mib<<20];
                using(var image=new ImageSource(seed.Path))image.Read(0,bytes);
                List<LabCycleRevision[]> history=[[]];
                LabCycle Prepare()=>live.Prepare()??throw new Exception("Expected a dirty snapshot.");
                void Commit(LabCycle plan,params LabCycleRevision[] rows)
                {
                    long generation=tree.Generation;
                    string receipt=log.Fingerprint!;
                    Require(generation>live.Generation && plan.Generation==history.Count+1 &&
                        plan.Origin==origin && plan.PreviousSha256==Hash(bytes),"stable source and next APFS XID");
                    var written=ReplayPlan(plan,bytes);
                    history.Add(rows);
                    Observe(written,history.ToArray(),plan.Generation);
                    live.Accept(plan,Hash(written).ToLowerInvariant());
                    bytes=written;
                    Reject<InvalidDataException>(()=>live.Accept(plan,plan.FinalSha256),"already accepted");
                    Require(live.Generation==generation && live.Current==plan && live.Prepare()==null &&
                        tree.Generation==generation && log.Fingerprint==receipt && session.Catalog==c &&
                        session.WorkspaceIdentity()==source && session.ImageCheck!.StoredSha256.Equals(
                            seed.Sha256,StringComparison.OrdinalIgnoreCase),"no-op flush, log and base image unchanged");
                }

                // New IDs follow creation order among objects that survive
                // preparation. Transient handles do not consume native IDs.
                tree.Delete(tree.Create(@"\transient",false,0));
                var dir=tree.Create(@"\z",true,0);
                var file=tree.Create(@"\z\file",false,0);
                byte[] data=new byte[65545];
                new Random(728).NextBytes(data);
                tree.Write(file,0,data);
                var removed=tree.Create(@"\a",false,0);
                var cancelled=Prepare();
                Reject<OperationCanceledException>(()=>live.Prepare(new(true)),"cancelled replacement");
                Reject<InvalidDataException>(()=>live.Accept(cancelled,cancelled.FinalSha256),"cancelled old plan");
                var first=Prepare();
                var second=Prepare();
                var foreign=new LabLiveCycle(origin,session,tree,guard).Prepare()!;
                Require(first.FinalSha256==second.FinalSha256 && second.FinalSha256==foreign.FinalSha256 &&
                    second.FinalSha256==LabWorkspaceCycle.Start(origin,session,tree,guard).FinalSha256,
                    "equivalent first plans and offline recipe");
                Reject<InvalidDataException>(()=>live.Accept(first,first.FinalSha256),"superseded plan");
                Reject<InvalidDataException>(()=>live.Accept(foreign,foreign.FinalSha256),"same bytes, different owner");
                Reject<InvalidDataException>(()=>live.Accept(second,seed.Sha256),"wrong independent digest");
                var info=file.Info;
                file.Body.Item=info with{Change=info.Change+1};
                Reject<InvalidDataException>(()=>live.Accept(second,second.FinalSha256),"uncommitted dispatcher change");
                file.Body.Item=info;
                Require(live.Generation==0 && live.Current==null,"no failed confirmation advanced");
                Commit(second,AsRow(dir,16,2,null),AsRow(file,17,16,data),AsRow(removed,18,2,[]));
                long last=live.Generation;
                file.DeletePending=true;
                Reject<InvalidDataException>(()=>live.Prepare(),"pending deletion even if generation unchanged");
                file.DeletePending=false;
                Require(live.Prepare()==null,"cancelled deletion did not consume XID");

                tree.Rename(dir,@"\album",false);
                tree.Delete(removed);
                var aborted=tree.Create(@"\unaccepted",false,0);
                var stale=Prepare();
                tree.Delete(aborted);
                var replacement=tree.Create(@"\a",false,0);
                tree.Write(replacement,0,"new"u8);
                Reject<InvalidDataException>(()=>live.Accept(stale,stale.FinalSha256),"writes between prepare and accept");
                Require(live.Current==second && live.Generation==last,"race preserved accepted predecessor");
                var sub=tree.Create(@"\archive",true,0);
                tree.Rename(file,@"\archive\note",false);
                tree.Resize(file,4093);
                var third=Prepare();
                Require(third.NextObjectId==21,"stable key allocation survived a discarded plan");
                Commit(third,AsRow(dir,16,2,null),AsRow(file,17,20,data[..4093]),
                    AsRow(replacement,19,2,"new"u8.ToArray()),AsRow(sub,20,2,null));

                foreach(var n in new[]{file,sub,dir,replacement})tree.Delete(n);
                var empty=Prepare();
                Require(empty.NextObjectId==21,"deletion preserved high water mark");
                Commit(empty);
                var reborn=tree.Create(@"\a",false,0);
                tree.Resize(reborn,(long)mib<<20);
                Reject<InvalidDataException>(()=>live.Prepare(),"unrepresentable data cannot be acknowledged");
                Require(live.Current==empty && live.Generation<tree.Generation,"capacity refusal held the old image");
                tree.Resize(reborn,0);
                tree.Write(reborn,3,"ok"u8);
                Commit(Prepare(),AsRow(reborn,21,2,[0,0,0,111,107]));
                if(mib==4)LiveFailures(session,origin,source,NewGuard);
            }
        }

        static LabCycleRevision AsRow(Node n,ulong id,ulong parent,byte[]? payload)
        {
            static ulong Time(ulong fileTime)=>(fileTime-(ulong)DateTime.UnixEpoch.ToFileTimeUtc())*100;
            var i=n.Info;
            return new(id,parent,n.Name,payload,Time(i.Creation),Time(i.Write),Time(i.Change),Time(i.Access));
        }

        static void LiveFailures(Session session,LabCycleOrigin origin,string source,Func<WorkspaceFileGuard> fresh)
        {
            var catalog=session.Catalog!;
            WorkspaceTree Tree(WorkspaceLog journal)=>new(catalog,journal,()=>1L<<30);
            using(var guard=fresh())
            using(var log=new WorkspaceLog(guard.Stream,new string('A',64),true))
                Reject<InvalidDataException>(()=>new LabLiveCycle(origin,session,Tree(log),guard),"wrong workspace identity");

            using(var guard=fresh())
            using(var log=new WorkspaceLog(guard.Stream,source,true))
            {
                var tree=Tree(log);
                var live=new LabLiveCycle(origin,session,tree,guard);
                var node=tree.Create(@"\file",false,0);
                tree.Write(node,0,"old"u8);
                var old=live.Prepare()!;
                live.Accept(old,Hash(old.Snapshot(LabCycleStage.Clean)));
                long before=live.Generation;
                long at=node.Info.Data!.Blocks[0].Offset+16+36; // page and block headers
                tree.Write(node,0,"now"u8);
                var pending=live.Prepare()!;
                // Corrupt an obsolete payload, not the active file. A replay
                // of only the latest manifest would miss this changed prefix.
                var stream=guard.Stream;
                stream.Position=at;
                int value=stream.ReadByte();
                Require(value=='o',"first byte of old payload");
                stream.Position=at;
                stream.WriteByte((byte)(value^1));
                stream.Flush(true);
                var current=new byte[3];
                Require(tree.Read(node,0,current)==current.Length && current.AsSpan().SequenceEqual("now"u8),
                    "current payload alone does not prove journal integrity");
                Reject<InvalidDataException>(()=>live.Accept(pending,pending.FinalSha256),"stale historical fingerprint");
                Require(live.Current==old && live.Generation==before,"corrupt history never advanced the cursor");
            }

            using(var guard=fresh())
            using(var log=new WorkspaceLog(guard.Stream,source,true))
            {
                var tree=Tree(log);
                var live=new LabLiveCycle(origin,session,tree,guard);
                var item=tree.Create(@"\retire",false,0);
                var first=live.Prepare()!;
                live.Accept(first,Hash(first.Snapshot(LabCycleStage.Clean)));
                tree.Delete(item);
                var empty=live.Prepare()!;
                live.Accept(empty,Hash(empty.Snapshot(LabCycleStage.Clean)));
                long acknowledged=live.Generation;
                // A checksum-valid new commit with unchanged visible nodes
                // must not lower the previous workspace allocation cursor.
                var state=WorkspaceManifest.Decode(log.Metadata!);
                log.Commit((state with{NextKey=WorkspaceTree.FirstNew}).Encode());
                Reject<InvalidDataException>(()=>live.Prepare(),"rollback of retired workspace keys");
                Require(live.Generation==acknowledged && live.Current==empty,"rollback kept previous checkpoint");
            }

            using(var guard=fresh())
            using(var log=new WorkspaceLog(guard.Stream,source,true))
            {
                var tree=Tree(log);
                var live=new LabLiveCycle(origin,session,tree,guard);
                tree.Create(@"\version",false,0);
                var pending=live.Prepare()!;
                session.Read(session.Active!.Selection.Volumes.Single());
                Reject<InvalidDataException>(()=>live.Accept(pending,pending.FinalSha256),"session catalog was replaced");
                Require(live.Current==null && live.Generation==0,"new session not silently adopted");
            }
        }
    }
}

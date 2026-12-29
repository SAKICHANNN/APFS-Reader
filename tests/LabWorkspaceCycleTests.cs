using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabWorkspaceCycleTests(string root)
    {
        int start=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((root=="artifacts" || root==artifacts) && typeof(Suite).Assembly.Location.StartsWith(
            Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "local lab runner only");
        using var pin=new InputPath(artifacts);
        string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
        using var scratchPin=new InputPath(scratch);
        string folder=CycleCases.CreateWorkspaceDirectory();
        using var folderPin=new InputPath(folder);
        Console.WriteLine("WORKSPACE CYCLE  "+folder);

        WorkspaceFileGuard FreshLog()=>WorkspaceFileGuard.Open(Path.Combine(folder,Guid.NewGuid().ToString("N")+".apfswork"),true);
        static WorkspaceTree Tree(Session s,WorkspaceLog log)=>new(s.Catalog!,log,()=>1L<<30);
        Session Open(byte[] bytes,string name)
        {
            string path=Path.Combine(folder,name+".apfs");
            using(var file=FreshImageFile.Create(path,bytes.Length))
            {
                file.Append(bytes);
                using(var read=file.Seal())
                {
                    var view=new Container(read).OpenBest();
                    Require(view.CheckSpace(view.Read(view.Volumes.Single())).Consistent,"sealed fixture allocation");
                }
                file.Commit();
                Console.WriteLine(name+"  "+file.Sha256);
            }
            var session=Session.Image(path);
            try
            {
                var view=session.Inspect(session.Layout.Single());
                session.Read(view.Selection.Volumes.Single());
                Require(session.CheckSpace().Consistent,"source allocation");
                return session;
            }
            catch{session.Dispose();throw;}
        }
        static byte[] Blank(int mib)=>new LabCycle(mib,[new(2,"stub",null)]).Snapshot(LabCycleStage.Blank);
        var data=new byte[196701];
        new Random(4018).NextBytes(data);
        const ulong stamp=1770000000123457700;
        ulong epoch=(ulong)DateTime.UnixEpoch.ToFileTimeUtc(),time=epoch+stamp/100;
        const string path=@"\收件箱\Café.bin";
        LabCycle two,three,four;
        using(var s=Open(Blank(4),"blank"))
        {
            string id=s.WorkspaceIdentity();
            using var guard=FreshLog();
            using var log=new WorkspaceLog(guard.Stream,id,true);
            var tree=Tree(s,log);
            var stale=Tree(s,log);
            Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,guard),"no committed state");
            tree.Create(@"\收件箱",true,0);
            var file=tree.Create(path,false,0);
            tree.Write(file,0,data);
            tree.Basic(file,uint.MaxValue,time,time+1,time+2,time+3);
            tree.Create(@"\Z",false,0);
            tree.Create(@"\gone",false,0);
            tree.Delete(tree.Create(@"\temporary",false,0));
            var receipt=WorkspaceReceipt.Capture(log,guard.Stream,id);
            Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,stale,guard),"stale dispatcher");
            Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(16,s,tree,guard),"geometry");
            Reject<OperationCanceledException>(()=>LabWorkspaceCycle.Start(4,s,tree,guard,new(true)),"cancellation");
            file.DeletePending=true;
            Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,guard),"pending deletion");
            file.DeletePending=false;
            file.Body.Links++;
            Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,guard),"linked body");
            file.Body.Links--;
            var info=file.Info;
            file.Body.Item=info with{Access=time+99};
            Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,guard),"uncommitted time");
            file.Body.Item=info;

            using(var other=FreshLog())
            using(var otherLog=new WorkspaceLog(other.Stream,id,true))
            {
                Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,other),"different handle");
                using var alternate=FreshLog();
                using var second=new WorkspaceLog(alternate.Stream,id,true);
                var a=Tree(s,otherLog);
                var b=Tree(s,second);
                a.Write(a.Create(@"\note",false,0),0,"same length A"u8);
                b.Write(b.Create(@"\note",false,0),0,"same length B"u8);
                var one=WorkspaceReceipt.Capture(otherLog,other.Stream,id);
                var wrong=WorkspaceReceipt.Capture(second,alternate.Stream,id);
                Require(one.Generation==wrong.Generation && one.Bytes==wrong.Bytes && one.Sha256!=wrong.Sha256,
                    "same generation and length with different commits");
                Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,b,alternate,expected:one.Sha256),"wrong receipt");
            }
            using(var foreign=FreshLog())
            using(var bad=new WorkspaceLog(foreign.Stream,new string('A',64),true))
            {
                var t=Tree(s,bad);
                t.Create(@"\file",false,0);
                Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,t,foreign),"wrong source binding");
            }

            two=LabWorkspaceCycle.Start(4,s,tree,guard,expected:receipt.Sha256.ToLowerInvariant());
            Require(WorkspaceReceipt.Capture(log,guard.Stream,id)==receipt && two.NextObjectId==20 &&
                two.PreviousSha256==LabCycle.BlankSha256(4),"unchanged log and starting point");
            using var clone=FreshLog();
            guard.Stream.Position=0;
            guard.Stream.CopyTo(clone.Stream);
            clone.Stream.Flush(true);
            tree.Write(file,0,"later"u8);
            Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,guard,expected:receipt.Sha256),"later log");
            using var loaded=new WorkspaceLog(clone.Stream,id,false);
            Require(LabWorkspaceCycle.Start(4,s,Tree(s,loaded),clone,expected:receipt.Sha256).FinalSha256==two.FinalSha256,
                "independent replay of the sealed bytes after the live tree changed");
            CheckRefusals(s,id);
        }
        using(var s=Open(two.Snapshot(LabCycleStage.Clean),"second"))
        {
            string id=s.WorkspaceIdentity();
            var c=s.Catalog!;
            var source=c.Find(path)!;
            var inode=source.Inode!;
            Require(source.ObjectId==17 && source.Parent!.ObjectId==16 && c.Find("Z")!.ObjectId==18 &&
                c.Find("gone")!.ObjectId==19 && Contents(c,path).SequenceEqual(data),"creation IDs and contents");
            Require(inode.Created.Word==stamp && inode.Accessed.Word==stamp+100 &&
                inode.Modified.Word==stamp+200 && inode.Changed.Word==stamp+300,"four non-root times");
            using var guard=FreshLog();
            using var log=new WorkspaceLog(guard.Stream,id,true);
            var tree=Tree(s,log);
            var file=tree.Find(path)!;
            tree.Create(@"\New",true,0);
            tree.Write(file,65535,"XYZ"u8);
            tree.Resize(file,160000);
            tree.Resize(file,185000);
            tree.Rename(file,@"\New\edited",false);
            tree.Delete(tree.Find(@"\收件箱")!);
            tree.Delete(tree.Find(@"\gone")!);
            tree.Write(tree.Create(@"\gone",false,0),3,"ok"u8);
            var receipt=WorkspaceReceipt.Capture(log,guard.Stream,id);
            var wrong=new LabCycle(4,[new(2,"different",null)]);
            Reject<InvalidDataException>(()=>LabWorkspaceCycle.Advance(wrong,s,tree,guard),"same XID, wrong base");
            three=LabWorkspaceCycle.Advance(two,s,tree,guard,expected:receipt.Sha256);
            Require(WorkspaceReceipt.Capture(log,guard.Stream,id)==receipt && Contents(c,path).SequenceEqual(data) &&
                three.PreviousSha256==two.FinalSha256 && three.NextObjectId==22,"predecessor and source unchanged");
        }
        using(var s=Open(three.Snapshot(LabCycleStage.Clean),"third"))
        {
            using var guard=FreshLog();
            using var log=new WorkspaceLog(guard.Stream,s.WorkspaceIdentity(),true);
            var c=s.Catalog!;
            var expected=new byte[185000];
            data.AsSpan(0,160000).CopyTo(expected);
            "XYZ"u8.CopyTo(expected.AsSpan(65535));
            var e=c.Find(@"\New\edited")!;
            Require(e.ObjectId==17 && e.Parent!.ObjectId==20 && e.Inode!.Created.Word==stamp &&
                c.Find("Z")!.ObjectId==18 && c.Find("gone")!.ObjectId==21 && c.Find(path)==null &&
                Contents(c,@"\New\edited").SequenceEqual(expected) && Contents(c,@"\gone").SequenceEqual(new byte[]{0,0,0,111,107}),
                "inherited pages, sparse extension, move and no inode reuse");
            var tree=Tree(s,log);
            foreach(var name in new[]{@"\New\edited",@"\New",@"\Z",@"\gone"})tree.Delete(tree.Find(name)!);
            four=LabWorkspaceCycle.Advance(three,s,tree,guard);
            Require(four.NextObjectId==22,"deleting all objects preserves high water mark");
        }
        using(var s=Open(four.Snapshot(LabCycleStage.Clean),"fourth"))
        {
            using var guard=FreshLog();
            using var log=new WorkspaceLog(guard.Stream,s.WorkspaceIdentity(),true);
            var tree=Tree(s,log);
            Require(tree.Root.Children!.Count==0,"all removed");
            tree.Create(@"\first",false,0);
            var five=LabWorkspaceCycle.Advance(four,s,tree,guard);
            using var input=new BufferSource(five.Snapshot(LabCycleStage.Clean));
            var view=new Container(input).OpenBest();
            Require(five.NextObjectId==23 && view.Read(view.Volumes.Single()).Find("first")!.ObjectId==22,
                "new inode after empty tree");
        }

        // A second valid allocation layout with a different unused byte must
        // fail even when the journal is bound to that exact changed image.
        byte[] changed=Blank(4);
        changed[^19]^=1;
        using(var s=Open(changed,"changed-unused"))
        {
            using var guard=FreshLog();
            using var log=new WorkspaceLog(guard.Stream,s.WorkspaceIdentity(),true);
            var tree=Tree(s,log);
            tree.Create(@"\x",false,0);
            Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,guard),"unused byte in predecessor");
        }
        var precise=LabCycle.Start(4,[new(16,2,"precise",[],stamp+1,stamp+2,stamp+3,stamp+4)]);
        using(var s=Open(precise.Snapshot(LabCycleStage.Clean),"precise"))
        {
            using var guard=FreshLog();
            using var log=new WorkspaceLog(guard.Stream,s.WorkspaceIdentity(),true);
            var tree=Tree(s,log);
            tree.Create(@"\sibling",false,0);
            var result=LabWorkspaceCycle.Advance(precise,s,tree,guard);
            using var input=new BufferSource(result.Snapshot(LabCycleStage.Clean));
            var view=new Container(input).OpenBest();
            var inode=view.Read(view.Volumes.Single()).Find("precise")!.Inode!;
            Require(inode.Created.Word==stamp+1 && inode.Modified.Word==stamp+2 && inode.Changed.Word==stamp+3 &&
                inode.Accessed.Word==stamp+4,"preserve all sub-FILETIME remainders");
        }
        using(var s=Open(Blank(16),"larger"))
        {
            using var guard=FreshLog();
            using var log=new WorkspaceLog(guard.Stream,s.WorkspaceIdentity(),true);
            var tree=Tree(s,log);
            tree.Create(@"\large",false,0);
            var result=LabWorkspaceCycle.Start(16,s,tree,guard);
            Require(result.ExpectedSize==16L<<20 && result.PreviousSha256==LabCycle.BlankSha256(16),"16 MiB profile");
        }
        Console.WriteLine($"PASS  {count-start} offline workspace cycle checks");

        void CheckRefusals(Session s,string id)
        {
            using(var flags=FreshLog())
            using(var log=new WorkspaceLog(flags.Stream,id,true))
            {
                var tree=Tree(s,log);
                var n=tree.Create(@"\flag",false,0);
                foreach(uint attr in new uint[]{1,2,4,0x100,0x2000})
                {
                    tree.Basic(n,attr,0,0,0,0);
                    Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,flags),"lossy attributes "+attr);
                }
                tree.Basic(n,0,epoch,0,0,0);
                Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,flags),"invalid time");
                tree.Basic(n,0,time,0,0,0);
                Reject<WorkspaceRefused>(()=>tree.Create(@"\FLAG",false,0),"case alias");
                tree.Rename(n,"\\Cafe\u0301",false);
                tree.Create(@"\Café",false,0);
                Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,flags),"NFC alias");
                tree.Rename(n,@"\huge",false);
                tree.Resize(n,5L<<20);
                Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,flags),"payload budget");
            }
            using(var tail=FreshLog())
            using(var log=new WorkspaceLog(tail.Stream,id,true))
            {
                var tree=Tree(s,log);
                tree.Create(@"\x",false,0);
                log.Append("unpublished"u8);
                using var copy=FreshLog();
                tail.Stream.Position=0;
                tail.Stream.CopyTo(copy.Stream);
                copy.Stream.Flush(true);
                using var recovered=new WorkspaceLog(copy.Stream,id,false);
                Require(recovered.RecoveredTailBytes>0,"torn workspace evidence");
                Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,Tree(s,recovered),copy),"recovered tail");
                Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,tail),"uncommitted append");
            }
            using(var corrupt=FreshLog())
            using(var log=new WorkspaceLog(corrupt.Stream,id,true))
            {
                var tree=Tree(s,log);
                var n=tree.Create(@"\broken",false,0);
                tree.Write(n,0,data);
                var file=corrupt.Stream;
                long at=n.Info.Data!.Blocks[1].Offset+100;
                file.Position=at;
                int val=file.ReadByte();
                Require(val>=0,"synthetic corruption offset");
                file.Position=at;
                file.WriteByte((byte)(val^1));
                file.Flush(true);
                Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,s,tree,corrupt),"corrupt data block");
                Require(log.Faulted,"fault locked");
            }
        }
    }

    static partial class CycleCases
    {
        internal static string CreateWorkspaceDirectory()
        {
            string path=Path.GetFullPath(Path.Combine("artifacts","scratch","workspace-cycle-"+Guid.NewGuid().ToString("N")));
            if(!CreateCycleDirectory(path,0))throw new IOException("Cannot create test folder.");
            return path;
        }
    }
}

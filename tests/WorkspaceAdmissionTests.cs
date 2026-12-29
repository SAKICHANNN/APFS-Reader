using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceAdmissionTests(string root)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((root=="artifacts" || root==artifacts) && typeof(Suite).Assembly.Location.StartsWith(
            Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "local test assembly only");
        using var pin=new InputPath(artifacts);
        string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
        using var scratchPin=new InputPath(scratch);
        CycleCases.Admission(Path.Combine(scratch,"admission-"+Guid.NewGuid().ToString("N")));
        Console.WriteLine($"PASS  {count-before} blank-volume admission checks");
    }

    static partial class CycleCases
    {
        static void Denied(WorkspaceTree tree,int status,Action action)
        {
            var log=tree.CommittedLog;
            var prior=(tree.Generation,tree.StoredBytes,tree.AdmissionSpace,log.Fingerprint);
            var root=tree.Root.Info;
            try{action();}
            catch(WorkspaceRefused e)
            {
                Require(e.Status==status && !tree.Failed && ReferenceEquals(root,tree.Root.Info) &&
                    prior==(tree.Generation,tree.StoredBytes,tree.AdmissionSpace,log.Fingerprint) && prior.Fingerprint!=null,
                    $"refusal {status:X8} (got {e.Status:X8}) leaves committed bytes and quota intact");
                return;
            }
            throw new Exception("Unexpected admission");
        }

        // Rejecting a partial-tail truncate must happen before it can append
        // a replacement chunk. A successful precheck must not be vetoed later.
        sealed class ProbeAdmission:IWorkspaceAdmission
        {
            readonly BlankVolumeAdmission limits=new(8);
            public long CapacityBytes=>limits.CapacityBytes;
            internal bool RejectLength,RejectManifest;
            public long Check(WorkspaceManifest candidate)=>RejectManifest?
                throw new WorkspaceRefused(STATUS_ACCESS_DENIED):limits.Check(candidate);
            public long CheckLength(WorkspaceManifest current,WorkspaceContent update,long length)=>RejectLength?
                throw new WorkspaceRefused(STATUS_DISK_FULL):limits.CheckLength(current,update,length);
        }

        internal static void Admission(string folder)
        {
            if(!CreateCycleDirectory(folder,0))throw new IOException("Cannot create admission test folder.");
            using var pin=new InputPath(folder);
            var cycle=new LabCycle(4,Version(2));
            using var blank=new BufferSource(cycle.Snapshot(LabCycleStage.Blank));
            static Catalog Reviewed(ISource source)
            {
                var view=new Container(source).OpenBest();
                var catalog=view.Read(view.Volumes.Single());
                Require(view.CheckSpace(catalog).Consistent,"synthetic catalog");
                return catalog;
            }
            var catalog=Reviewed(blank);
            WorkspaceLog Log(string name)
            {
                var log=new WorkspaceLog(new FileStream(Path.Combine(folder,name+".apfswork"),FileMode.CreateNew,
                    FileAccess.ReadWrite,FileShare.None,1),cycle.PreviousSha256,true);
                log.StartFingerprint();
                return log;
            }
            const long free=1L<<30;
            Reject<ArgumentOutOfRangeException>(()=>new BlankVolumeAdmission(0),"empty budget");
            using(var log=Log("ordinary"))
            {
                using var full=new BufferSource(cycle.Snapshot(LabCycleStage.Clean));
                var foreign=new WorkspaceTree(Reviewed(full),log,()=>free);
                Reject<InvalidOperationException>(()=>foreign.Bind(new BlankVolumeAdmission(5)),"nonblank source");
                var tree=new WorkspaceTree(catalog,log,()=>free);
                var file=tree.Create("\\e\u0301",false,2);
                tree.Basic(file,2,1,2,3,4);
                tree.Resize(file,1L<<34);
                Require(tree.AdmissionSpace==null && file.Info.Creation==1 && file.Length==1L<<34 &&
                    file.Info.Attributes==(2|WorkspaceTree.Archive),"ordinary workspace retains hidden, archive, date and sparse rules");
                Reject<WorkspaceRefused>(()=>tree.Bind(new BlankVolumeAdmission(5)),"pre-existing invalid edits");
                tree.Rename(file,@"\still-editable",false);
                Require(tree.AdmissionSpace==null && !tree.Failed,"failed bind does not install a partial policy");
            }
            using(var log=Log("quota"))
            {
                long physical=free;
                var tree=new WorkspaceTree(catalog,log,()=>physical);
                tree.Bind(new BlankVolumeAdmission(6));
                Reject<InvalidOperationException>(()=>tree.Bind(new BlankVolumeAdmission(12)),"one binding");
                var dir=tree.Create(@"\d",true,WorkspaceTree.Directory|WorkspaceTree.Archive);
                var a=tree.Create(@"\d\a",false,0);
                var b=tree.Create(@"\b",false,WorkspaceTree.Normal);
                tree.Write(a,B-1,[3]);
                tree.Resize(b,B+1);
                Require(tree.AdmissionSpace==(6L*B,0L) && tree.FreeBytes>0,"round each file up separately");
                Denied(tree,STATUS_DISK_FULL,()=>tree.Write(a,B,[4]));
                Denied(tree,STATUS_DISK_FULL,()=>tree.Write(a,long.MaxValue-1,[4]));
                Denied(tree,STATUS_DISK_FULL,()=>tree.Resize(b,long.MaxValue));
                Denied(tree,STATUS_DISK_FULL,()=>tree.Create(@"\new",false,0));
                Require(tree.Find(@"\new")==null && a.Length==B && b.Length==B+1,"unchanged nodes");
                tree.Write(a,0,[7]);
                tree.Rename(a,@"\b",true);
                Require(tree.AdmissionSpace==(6L*B,3L*B) && !b.Linked && a.Path==@"\b","replacement frees victim");
                tree.Resize(a,B+7);
                tree.Resize(a,1);
                Require(tree.AdmissionSpace==(6L*B,3L*B),"tail shrink releases page");
                var replay=new WorkspaceTree(catalog,log,()=>free);
                replay.Bind(new BlankVolumeAdmission(6));
                byte[] read=[0];
                Require(replay.AdmissionSpace==tree.AdmissionSpace && replay.Read(replay.Find(@"\b")!,0,read)==1 &&
                    read[0]==7,"committed replay recovers budget and bytes");
                physical=1;
                Denied(tree,STATUS_DISK_FULL,()=>tree.Delete(a));
                physical=free;
                tree.Overwrite(a,0,true);
                tree.Delete(a);
                tree.Delete(dir);
                Require(tree.AdmissionSpace==(6L*B,6L*B) && tree.StoredBytes>6*B,"live quota independent of retained log");
            }
            using(var log=Log("probe"))
            {
                var tree=new WorkspaceTree(catalog,log,()=>free);
                var probe=new ProbeAdmission();
                tree.Bind(probe);
                var file=tree.Create(@"\tail",false,0);
                tree.Write(file,0,[1,2,3]);
                probe.RejectLength=true;
                Denied(tree,STATUS_DISK_FULL,()=>tree.Resize(file,1));
                Denied(tree,STATUS_DISK_FULL,()=>tree.Write(file,1,[9]));
                probe.RejectLength=false;
                probe.RejectManifest=true;
                Denied(tree,STATUS_ACCESS_DENIED,()=>tree.Rename(file,@"\other",false));
                tree.Resize(file,1);
                tree.Write(file,1,[5]);
                byte[] data=new byte[2];
                Require(file.Path==@"\tail" && tree.Read(file,0,data)==2 && data is [1,5] && !tree.Failed,
                    "single pre-append decision for tail rewrite and write");
            }
            using(var log=Log("names"))
            {
                var tree=new WorkspaceTree(catalog,log,()=>free);
                tree.Bind(new BlankVolumeAdmission(256));
                Denied(tree,STATUS_ACCESS_DENIED,()=>tree.Basic(tree.Root,0,0,0,0,0));
                Denied(tree,STATUS_ACCESS_DENIED,()=>tree.Basic(tree.Root,uint.MaxValue,0,0,WorkspaceTree.Now,0));
                tree.Basic(tree.Root,WorkspaceTree.Archive,0,0,WorkspaceTree.Now,0,automatic:true);
                Require(tree.Generation==0,"no manual or cleanup changes to root");
                Denied(tree,STATUS_OBJECT_NAME_INVALID,()=>tree.Create("\\e\u0301",false,0));
                Denied(tree,STATUS_OBJECT_NAME_INVALID,()=>tree.Create("\\bad\ufdd0",false,0));
                string edge=@"\"+new string('x',118)+"🌍";
                Denied(tree,STATUS_NAME_TOO_LONG,()=>tree.Create(edge+"x",false,0));
                Denied(tree,STATUS_NOT_SUPPORTED,()=>tree.Create(@"\hidden",false,2));
                Denied(tree,STATUS_NOT_SUPPORTED,()=>tree.Create(@"\system",true,4));
                Denied(tree,STATUS_NOT_SUPPORTED,()=>tree.Create(@"\system.bin",false,6));
                var file=tree.Create(edge,false,0);
                Require(file.Key==WorkspaceTree.FirstNew,"refused edits do not consume keys");
                Denied(tree,STATUS_NOT_SUPPORTED,()=>tree.Overwrite(file,0x4000,true));
                Denied(tree,STATUS_NOT_SUPPORTED,()=>tree.Basic(file,1,0,0,0,0));
                ulong epoch=(ulong)DateTime.UnixEpoch.ToFileTimeUtc(),last=epoch+long.MaxValue/100;
                Denied(tree,STATUS_INVALID_PARAMETER,()=>tree.Basic(file,uint.MaxValue,epoch,0,0,0));
                Denied(tree,STATUS_INVALID_PARAMETER,()=>tree.Basic(file,uint.MaxValue,0,0,last+1,0));
                tree.Basic(file,WorkspaceTree.Archive,epoch+1,last,epoch+1,last);
                tree.Rename(file,@"\é",false);
                const string one="13976149490633136",two="30014987371679333";
                Require((I32(ImageTree.DirectoryKey(2,one),8)>>10)==(I32(ImageTree.DirectoryKey(2,two),8)>>10),
                    "known encoder collision");
                tree.Create(@"\display",true,0);
                tree.Create(@"\display\"+one,false,0);
                var other=tree.Create(@"\"+two,false,0);
                Denied(tree,STATUS_OBJECT_NAME_COLLISION,()=>tree.Rename(other,@"\display\"+two,false));
                string path="";
                for(int i=1;i<=32;i++)tree.Create(path+=@"\d",true,0);
                Denied(tree,STATUS_NAME_TOO_LONG,()=>tree.Create(path+@"\file",false,0));
                Denied(tree,STATUS_NAME_TOO_LONG,()=>tree.Rename(tree.Find(@"\display")!,path[..^2]+@"\moved",false));
                tree.Rename(other,path[..^2]+@"\file",false);
                Require(tree.Find(@"\display\"+one)!=null && !tree.Failed,"depth applies to the entire moved subtree");
            }
            using(var log=Log("count"))
            {
                // Restore the boundary in one commit, avoiding 1,536 disk flush pairs.
                const int limit=1536;
                var names=Enumerable.Range(0,limit).Select(i=>new WorkspaceName(WorkspaceTree.FirstNew+(ulong)i,
                    1,$"entry-{i:D4}",false,false)).ToArray();
                ulong t=WorkspaceTree.Now;
                var contents=names.Select(n=>new WorkspaceContent(n.Key,WorkspaceTree.Normal,t,t,t,t,
                    WorkspaceData.Original(0))).ToArray();
                log.Commit(new WorkspaceManifest(WorkspaceTree.FirstNew+limit,names,contents).Encode());
                var tree=new WorkspaceTree(catalog,log,()=>free);
                tree.Bind(new BlankVolumeAdmission(limit+8));
                Denied(tree,STATUS_DISK_FULL,()=>tree.Create(@"\overflow",false,0));
                tree.Delete(tree.Find(@"\entry-0000")!);
                tree.Create(@"\replacement",true,0);
                Require(tree.Root.Children!.Count==limit && tree.AdmissionSpace==(B*(limit+8),8L*B),"node cap reuse");
            }
        }
    }
}

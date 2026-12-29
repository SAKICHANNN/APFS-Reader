using Apfs.Core;
using Apfs.Mount;
using Microsoft.Win32.SafeHandles;
using System.IO.Pipes;
using System.Security.Cryptography;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    // FileStream requires a valid handle. Borrow one end of a private anonymous
    // pipe solely for construction. Every journal byte stays in the MemoryStream.
    sealed class ContinuationFile(SafeFileHandle handle):FileStream(handle,FileAccess.ReadWrite,1,false)
    {
        readonly MemoryStream bytes=new();
        public override bool CanSeek=>true;
        public override long Length=>bytes.Length;
        public override long Position {get=>bytes.Position;set=>bytes.Position=value;}
        internal Action? Barrier;
        public override void Flush(bool flushToDisk)
        {
            if(flushToDisk)Barrier?.Invoke();
        }
        public override void Write(ReadOnlySpan<byte> source)=>bytes.Write(source);
        public override int Read(Span<byte> destination)=>bytes.Read(destination);
    }

    public static void ContinuationAdmissionTests()
    {
        int before=count;
        const ulong t=FreshTime,first=WorkspaceTree.FirstNew;
        const int page=4096;
        var initial=LabCycle.StartVolume(LabCycleOrigin.Fixture(4),[
            new(16,2,"a",new byte[page+1],t,t,t,t),new(70,2,"dir",null,t,t,t,t),
            new(71,70,"b",[9],t,t,t,t),new(93,2,"zero",[],t,t,t,t)]);
        byte[] image=initial.Snapshot(LabCycleStage.Clean);
        using var source=new BufferSource(image);
        var selection=new Container(source).OpenBest();
        var catalog=selection.Read(selection.Volumes.Single());
        Require(selection.CheckSpace(catalog).Consistent,"verified synthetic source");
        using var pipe=new AnonymousPipeServerStream(PipeDirection.Out);
        using var handle=new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(),ownsHandle:false);
        using var log=new WorkspaceLog(new ContinuationFile(handle),initial.FinalSha256,true);
        log.StartFingerprint();
        WorkspaceTree Replay()=>new(catalog,log,()=>1L<<30);
        var tree=Replay();
        var a=tree.Find(@"\a")!;
        var b=tree.Find(@"\dir\b")!;
        var dir=tree.Find(@"\dir")!;
        var zero=tree.Find(@"\zero")!;
        var original=a.Body.Source!;
        Require(original.ObjectId==16 && a.Key!=original.ObjectId,"workspace keys are not inodes");
        original.NameSet=[original,original];
        try{Reject<InvalidDataException>(()=>new ContinuationAdmission(7,tree),"linked source");}
        finally{original.NameSet=null;}
        var policy=new ContinuationAdmission(7,tree);
        Reject<InvalidOperationException>(()=>tree.Bind(new BlankVolumeAdmission(7)),"ordinary blank gate");
        Reject<InvalidOperationException>(()=>Replay().BindContinuation(policy),"foreign policy");
        Reject<WorkspaceRefused>(()=>tree.BindContinuation(new(6,tree)),"source itself exceeds quota");
        Require(tree.AdmissionSpace==null,"no partial binding");
        tree.BindContinuation(policy);
        Reject<InvalidOperationException>(()=>tree.BindContinuation(policy),"one bind only");
        void Free(int pages)=>Require(tree.AdmissionSpace==(7L*page,(long)pages*page),"visible page quota "+pages);
        void Deny(int status,Action act)
        {
            var state=(tree.Generation,tree.StoredBytes,tree.AdmissionSpace,log.Fingerprint);
            try{act();}
            catch(WorkspaceRefused e)
            {
                Require(e.Status==status && !tree.Failed && state==
                    (tree.Generation,tree.StoredBytes,tree.AdmissionSpace,log.Fingerprint),"pre-append refusal");
                return;
            }
            throw new Exception("unexpected edit");
        }
        void Bad(WorkspaceManifest manifest)=>Reject<WorkspaceRefused>(()=>policy.Check(manifest),"foreign overlay");
        Free(0);
        Bad(new(first,[new(55,1,"unknown",false,false)],[]));
        Bad(new(first,[],[a.Info with{Key=55}]));
        Bad(new(first,[new(a.Key,1,"file",true,false)],[]));
        Bad(new(first,[new(dir.Key,0,"",true,true)],[])); // surviving child
        Bad(new(first,[new(b.Key,a.Key,"b",false,false)],[]));
        Bad(new(first,[new(a.Key,1,"ZERO",false,false)],[]));
        Bad(new(first,[new(a.Key,1,"$RECYCLE.BIN",false,false)],[]));
        Bad(new(first,[new(a.Key,1,"13976149490633136",false,false),
            new(zero.Key,1,"30014987371679333",false,false)],[])); // distinct names, same APFS hash
        Bad(new(first,[new(a.Key,0,"",false,true)],[a.Info]));
        Bad(new(first,[],[a.Info with{Data=WorkspaceData.Original(page+2)}]));
        Bad(new(first,[],[tree.Root.Info with{Access=1}]));
        Bad(new(first+1,[new(first,1,"fake",false,false)],[a.Info with{Key=first}]));
        Require(policy.Check(new(first,[new(a.Key,1,"zero",false,false),
            new(zero.Key,1,"a",false,false)],[]))==0,"simultaneous name swap");
        Deny(STATUS_DISK_FULL,()=>tree.Create(@"\full",false,0));
        Deny(STATUS_DISK_FULL,()=>tree.Resize(zero,long.MaxValue));
        Deny(STATUS_DISK_FULL,()=>tree.Write(a,2*page,[7]));
        Deny(STATUS_OBJECT_NAME_INVALID,()=>tree.Rename(a,"\\e\u0301",false));
        Deny(STATUS_NAME_TOO_LONG,()=>tree.Rename(dir,"\\"+new string('x',121),false));
        tree.Write(a,page,[8]);
        Free(0);
        tree.Resize(a,page);
        Free(1);
        tree.Rename(dir,@"\folder",false);
        tree.Rename(b,@"\zero",true);
        Free(2);
        Require(!zero.Linked && b.Body.Source!.ObjectId==71,"source replaces source");
        tree.Delete(dir);
        Free(3);
        var folder=tree.Create(@"\new",true,0);
        var file=tree.Create(@"\new\file",false,0);
        tree.Write(file,0,[1,2]);
        Free(0);
        Deny(STATUS_DISK_FULL,()=>tree.Write(file,page,[9]));
        tree.Rename(file,@"\zero",true);
        Require(!b.Linked && file.Body.Source==null,"new replaces source");
        Free(2);
        tree.Rename(a,@"\zero",true);
        Require(!file.Linked && a.Body.Source==original,"source replaces new");
        Free(4);
        tree.Rename(a,@"\new\a",false);
        tree=Replay();
        var replay=new ContinuationAdmission(7,tree);
        tree.BindContinuation(replay);
        Free(4);
        Require(tree.Find(@"\folder")==null && tree.Find(@"\zero")==null &&
            tree.Find(@"\new")!.Key==folder.Key && tree.Find(@"\new\a")!.Body.Source==original,
            "rebuild from original catalog after deletions and moves");
        Reject<WorkspaceRefused>(()=>replay.Check(new(first+2,[],[])),"deleted originals cannot reappear");
        var moved=tree.Find(@"\new\a")!;
        tree.Resize(moved,5*page);
        Free(0);
        tree.Overwrite(moved,0,true);
        Free(5);
        tree.Delete(moved);
        tree.Delete(tree.Find(@"\new")!);
        Free(7);
        // A replay at the 1536-item limit with four inherited records and
        // 1532 new ones. A moved directory must fit with its entire subtree.
        using var secondHandle=new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(),ownsHandle:false);
        using var fullLog=new WorkspaceLog(new ContinuationFile(secondHandle),initial.FinalSha256,true);
        var rows=Enumerable.Range(0,1532).Select(i=>new WorkspaceName(first+(ulong)i,
            i is >0 and <31?first+(ulong)i-1:1,$"item-{i:D4}",true,false)).ToArray();
        ulong stamp=WorkspaceTree.Now;
        var bodies=rows.Select(r=>new WorkspaceContent(r.Key,WorkspaceTree.Directory,stamp,stamp,stamp,stamp,null)).ToArray();
        fullLog.Commit(new WorkspaceManifest(first+1532,rows,bodies).Encode());
        var full=new WorkspaceTree(catalog,fullLog,()=>1L<<30);
        full.BindContinuation(new(2000,full));
        Require(full.AdmissionSpace==(2000L*page,(2000L-1536-3)*page),"all original and new entries charged");
        Reject<WorkspaceRefused>(()=>full.Create(@"\one-too-many",false,0),"combined node cap");
        string path=string.Concat(rows.Take(31).Select(r=>"\\"+r.Name));
        Reject<WorkspaceRefused>(()=>full.Rename(full.Find(@"\dir")!,path+@"\dir",false),
            "child of a moved source directory exceeds depth");
        full.Delete(full.Find(@"\zero")!);
        full.Create(path+@"\file",false,0);
        Require(full.Generation==3 && full.Find(path+@"\file")!=null,"reuse one slot at the depth boundary");
        Require(initial.FinalSha256==Convert.ToHexString(SHA256.HashData(image)) && !log.Faulted,
            "source and journal healthy");
        Console.WriteLine($"PASS  {count-before} continuation admission checks");
    }
}

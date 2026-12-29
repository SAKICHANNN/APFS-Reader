using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void NativeImageTests(string root)
    {
        const int MiB=1<<20;
        const string label="新卷 · Café 📷";
        int start=count;
        var dir=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch","native-api-"+
            Guid.NewGuid().ToString("N")))).FullName;
        Console.WriteLine("NATIVE API  "+dir);
        string Image(string name)=>Path.Combine(dir,name+".apfs");
        string Work(string name)=>Path.Combine(dir,name+".apfswork");
        var originals=new Dictionary<string,string>();
        var ids=new HashSet<Guid>();
        static string Digest(string path)
        {
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(file));
        }
        void Remember(string path)=>originals.Add(path,Digest(path));
        void Unchanged()
        {
            foreach(var (path,sum) in originals)
                Require(Digest(path)==sum,"input or previous output changed: "+Path.GetFileName(path));
            Require(Directory.EnumerateFileSystemEntries(dir).ToHashSet().SetEquals(originals.Keys),
                "no additional output or abandoned stage");
        }
        static Catalog OpenImage(Session s)
        {
            var view=s.Inspect(s.Layout.Single());
            var catalog=s.Read(view.Selection.Volumes.Single());
            Require(view.Container.Latest.Xid==1 && catalog.Volume.Xid==1 && !catalog.NeedsAttention &&
                s.CheckSpace() is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} &&
                catalog.Allocations is {Complete:true,Conflicts:0,Unchecked:0},"reopened native allocation");
            return catalog;
        }

        // UTC file times, including a sub-millisecond remainder and distinct
        // values for creation, access, modification and metadata change.
        static ulong Ticks(int slot)=>1_706_000_000_001_237UL*10+(ulong)slot*1000;
        static void Date(WorkspaceTree tree,WorkspaceTree.Node node,int slot)
        {
            ulong value=(ulong)DateTime.UnixEpoch.ToFileTimeUtc()+Ticks(slot);
            tree.Basic(node,uint.MaxValue,value,value+1,value+2,value+3);
        }
        void Inspect(ImageResult result,string destination,int mib,
            Dictionary<string,(int Slot,byte[]? Bytes)> entries,string? input=null,string? work=null,long? generation=null)
        {
            Remember(destination);
            Require(result.Path==destination && result.Label==label && result.Bytes==(long)mib*MiB &&
                new FileInfo(destination).Length==result.Bytes && result.Sha256==originals[destination] &&
                result.VolumeId!=Guid.Empty && result.ContainerId!=Guid.Empty && ids.Add(result.VolumeId) &&
                ids.Add(result.ContainerId),"published path, independent file digest and fresh identities");
            Require(string.Equals(result.SourceSha256,input==null?null:originals[input],StringComparison.OrdinalIgnoreCase) &&
                result.WorkspaceSha256==(work==null?null:originals[work]) && result.Generation==generation,
                "receipt binds both complete inputs and generation");
            using var session=Session.Image(destination);
            var c=OpenImage(session);
            var rootInfo=c.Root.Inode!;
            Require(rootInfo.Created.Word>0 && rootInfo.Created.Word!=Ticks(6)*100 &&
                rootInfo.Created==rootInfo.Modified && rootInfo.Created==rootInfo.Changed &&
                rootInfo.Created==rootInfo.Accessed,"new root timestamp rather than inherited workspace metadata");
            int files=entries.Values.Count(v=>v.Bytes!=null);
            Require(session.Active!.Container.Uuid==result.ContainerId && c.Volume.Uuid==result.VolumeId &&
                c.Volume.Name==label && result.Files==files && result.Folders==entries.Count-files &&
                c.Volume.FileCount==(ulong)result.Files && c.Volume.DirectoryCount==(ulong)result.Folders &&
                result.DataBytes==entries.Values.Sum(v=>v.Bytes?.LongLength??0) &&
                result.FreeBytes>0 && result.FreeBytes==c.SpaceReview!.CountedFreeBytes &&
                result.FreeBytes==c.SpaceReview.ReportedFreeBytes,"independent directory counts, sizes and free bytes");
            var left=new HashSet<string>(entries.Keys,StringComparer.Ordinal);
            foreach(var e in c.Root.Descendants())
            {
                Require(left.Remove(e.OriginalPath) && !e.Renamed && !e.NeedsNameReview &&
                    e.Attributes.Count==0 && e.Inode!=null,"exact original path "+e.OriginalPath);
                var (slot,bytes)=entries[e.OriginalPath];
                var info=e.Inode!;
                ulong time=Ticks(slot)*100;
                Require(info.Created.Word==time && info.Accessed.Word==time+100 &&
                    info.Modified.Word==time+200 && info.Changed.Word==time+300,"four native times "+e.OriginalPath);
                if(bytes==null)Require(e.IsFolder && info.ChildCount==e.Children.Count,"directory count");
                else Require(e.Readable && e.VisibleNames==1 && e.Length==bytes.Length &&
                    Contents(c,e.Path).AsSpan().SequenceEqual(bytes),"file bytes including holes "+e.OriginalPath);
            }
            Require(left.Count==0,"no missing entries");
        }

        const string file=@"\照片\夏天 📷\Café.bin";
        var data=new byte[4*MiB];
        new Random(817).NextBytes(data.AsSpan(0,198723));
        "tail"u8.CopyTo(data.AsSpan(data.Length-4));
        string seed=Image("空白"),empty=Work("empty"),a=Work("a"),b=Work("b");
        Inspect(NativeImages.Create(seed,4,label),seed,4,[]);
        Reject<IOException>(()=>NativeImages.Create(seed,16),"create never replaces existing image");
        using(var s=Session.Image(seed))
        {
            OpenImage(s);
            using var guard=WorkspaceFileGuard.Open(empty,true);
            using var log=new WorkspaceLog(guard.Stream,s.WorkspaceIdentity(),true);
            Require(log.Generation==0 && log.FileBytes==4096,"valid empty log");
        }
        Remember(empty);
        string blank=Image("without-edits");
        Inspect(NativeImages.Save(seed,empty,blank),blank,4,[],seed,empty,0);

        // Both histories produce byte-identical final manifests, including
        // chunk references. Only an external hash of the log can distinguish
        // the retired bytes. A generation number is insufficient.
        (long Generation,byte[] Manifest) Write(string path,byte retired)
        {
            using var session=Session.Image(seed);
            var catalog=OpenImage(session);
            using var guard=WorkspaceFileGuard.Open(path,true);
            using var log=new WorkspaceLog(guard.Stream,session.WorkspaceIdentity(),true);
            var tree=new WorkspaceTree(catalog,log,guard.AvailableBytes);
            var dir1=tree.Create(@"\照片",true,0);
            var dir2=tree.Create(@"\照片\夏天 📷",true,0);
            var blob=tree.Create(file,false,0);
            var zero=tree.Create(@"\空.txt",false,0);
            var vacant=tree.Create(@"\空目录",true,0);
            tree.Write(blob,0,[retired]);
            tree.Write(blob,0,data.AsSpan(0,198723));
            tree.Write(blob,data.Length-4,data.AsSpan(data.Length-4));
            Date(tree,dir1,1);Date(tree,dir2,2);Date(tree,blob,3);Date(tree,zero,4);Date(tree,vacant,5);
            Date(tree,tree.Root,6);
            log.VerifyCommitted();
            try
            {
                NativeImages.Save(seed,path,Image("busy"),16);
                throw new Exception("live exclusive workspace accepted");
            }
            catch(IOException ex){Require((ex.HResult&0xffff)==32,"live workspace sharing violation");}
            return (log.Generation,log.Metadata!);
        }
        var first=Write(a,0x02);
        var other=Write(b,0xc1);
        Remember(a);Remember(b);
        Require(first.Generation==other.Generation && first.Manifest.AsSpan().SequenceEqual(other.Manifest) &&
            new FileInfo(a).Length==new FileInfo(b).Length && originals[a]!=originals[b],"distinct valid histories");
        Reject<InvalidDataException>(()=>NativeImages.Save(seed,b,Image("wrong-log"),16,originals[a]),
            "same source and generation, different full log");
        Reject<InvalidDataException>(()=>NativeImages.Save(blank,a,Image("wrong-image"),16,originals[a]),
            "workspace digest alone does not bind a different original");
        string interrupted=Work("interrupted");
        using(var fileStream=new FileStream(interrupted,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            fileStream.Write(File.ReadAllBytes(a));
            fileStream.Write("unfinished"u8);
        }
        Remember(interrupted);
        Reject<InvalidDataException>(()=>NativeImages.Save(seed,interrupted,Image("tail"),16,originals[interrupted]),
            "matching full SHA does not authorize a fallback through an uncommitted tail");
        RejectFresh(()=>NativeImages.Save(seed,a,Image("small"),expectedWorkspace:originals[a]),
            "sparse file materialization would exceed original capacity","新镜像容量不足","4 MiB","更大");
        string marked=Work("marked");
        using(var s=Session.Image(seed))
        {
            var c=OpenImage(s);
            using var guard=WorkspaceFileGuard.Open(marked,true);
            using var log=new WorkspaceLog(guard.Stream,s.WorkspaceIdentity(),true);
            var tree=new WorkspaceTree(c,log,guard.AvailableBytes);
            var fileWithFlags=tree.Create(@"\相机 📷.txt",false,0);
            tree.Basic(fileWithFlags,1|2,0,0,0,0);
        }
        Remember(marked);
        RejectFresh(()=>NativeImages.Save(seed,marked,Image("would-lose-flags"),4,originals[marked]),
            "actionable refusal through public Save","相机 📷.txt","只读","隐藏","工作区");
        Reject<IOException>(()=>NativeImages.Save(seed,a,blank,16),"save over existing file");
        Reject<IOException>(()=>NativeImages.Save(seed,a,seed,16),"save over original");
        Unchanged();

        string one=Image("第一代"),two=Image("第二代"),next=Work("second");
        var saved=NativeImages.Save(seed,a,one,16,originals[a].ToLowerInvariant());
        Inspect(saved,one,16,new()
        {
            ["/照片"]=(1,null),["/照片/夏天 📷"]=(2,null),["/照片/夏天 📷/Café.bin"]=(3,data),
            ["/空.txt"]=(4,[]),["/空目录"]=(5,null)
        },seed,a,first.Generation);

        long revision;
        byte[] edit=data[..196623];
        "replace"u8.CopyTo(edit.AsSpan(65533));
        using(var s=Session.Image(one))
        {
            var c=OpenImage(s);
            using var guard=WorkspaceFileGuard.Open(next,true);
            using var log=new WorkspaceLog(guard.Stream,s.WorkspaceIdentity(),true);
            var tree=new WorkspaceTree(c,log,guard.AvailableBytes);
            var blob=tree.Find(file)!;
            tree.Resize(blob,edit.Length);
            tree.Write(blob,65533,"replace"u8);
            tree.Delete(tree.Find(@"\空目录")!);
            tree.Rename(tree.Find(@"\照片")!,@"\归档",false);
            var text=tree.Create(@"\草稿.tmp",false,0);
            tree.Write(text,0,"新内容"u8);
            tree.Rename(text,@"\空.txt",true);
            Date(tree,text,7);Date(tree,blob,8);Date(tree,tree.Find(@"\归档")!,9);
            revision=tree.Generation;
        }
        Remember(next);
        const string logStep="核对完整工作区日志 SHA-256";
        int receipts=0;
        var final=NativeImages.Save(one,next,two,4,originals[next],progress:new OnLocalProgress(p=>
        {
            if(p.Step!=logStep || p.Count!=p.Total)return;
            receipts++;
            Require(!File.Exists(two),"target hidden until final input checks");
            try
            {
                using var reader=new FileStream(next,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
                throw new Exception("log was released during export");
            }
            catch(IOException e){Require((e.HResult&0xffff)==32,"log remains exclusively pinned");}
        }));
        Inspect(final,two,4,new()
        {
            ["/归档"]=(9,null),["/归档/夏天 📷"]=(2,null),["/归档/夏天 📷/Café.bin"]=(8,edit),
            ["/空.txt"]=(7,"新内容"u8.ToArray())
        },one,next,revision);
        Require(receipts==2,"whole-log checks before planning and after sealed readback");
        Unchanged();

        // The public methods own the stage. Check its observable lifetime
        // and exception receipt without opening the partial until they return.
        void Partial(Exception failure,long bytes)
        {
            string path=Directory.EnumerateFiles(dir,".apfs-*.partial").Single(p=>!originals.ContainsKey(p));
            Require(failure.Message.Contains(path,StringComparison.Ordinal) && new FileInfo(path).Length==bytes,
                "failure identifies retained partial and exact length");
            Remember(path);
        }
        void Cancel(string name,bool create,Func<ScanProgress,bool> trigger,long? retained)
        {
            using var cancel=new CancellationTokenSource();
            var progress=new OnLocalProgress(p=>{if(trigger(p))cancel.Cancel();});
            string output=Image(name);
            try
            {
                if(create)NativeImages.Create(output,4,label,cancel.Token,progress);
                else NativeImages.Save(one,next,output,4,originals[next],cancel.Token,progress);
                throw new Exception("missed cancellation: "+name);
            }
            catch(OperationCanceledException ex)
            {
                Require(cancel.IsCancellationRequested && ex.CancellationToken==cancel.Token &&
                    !File.Exists(output),"no publication on "+name);
                if(retained!=null)Partial(ex,retained.Value);
            }
            Unchanged();
        }
        Cancel("before-stage",false,p=>p.Step==logStep && p.Count==0,null);
        Cancel("before-data",true,p=>p.Step=="写入新镜像" && p.Count==0,0);
        Cancel("reread",true,p=>p.Step=="回读新镜像并核对 SHA-256" && p.Count==p.Total,4L*MiB);
        int checkedLogs=0;
        Cancel("last-check",false,p=>p.Step==logStep && p.Count==p.Total && ++checkedLogs==2,4L*MiB);
        string target=Image("race");
        try
        {
            NativeImages.Save(one,next,target,4,originals[next],progress:new OnLocalProgress(p=>
            {
                if(p.Step!="再次核对输入镜像及工作区")return;
                using var winner=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                winner.Write("concurrent writer"u8);
            }));
            throw new Exception("late target collision replaced a file");
        }
        catch(IOException ex)
        {
            Require(File.ReadAllBytes(target).AsSpan().SequenceEqual("concurrent writer"u8),"winner preserved");
            Remember(target);
            Partial(ex,4L*MiB);
        }
        Unchanged();
        Console.WriteLine("PASS  native create/save, exact log, two generations, cancellation and conflict  "+(count-start));
    }
}

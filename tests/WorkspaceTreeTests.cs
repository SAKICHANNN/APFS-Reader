using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using static Fsp.FileSystemBase;
using Node=Apfs.Mount.WorkspaceTree.Node;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceTreeTests(string root)
    {
        MountRuntime.Prepare();
        WorkspaceMergeCases.Run(root);
    }

    // Exercise actual local logs and fresh Sessions, with no drive registration.
    static class WorkspaceMergeCases
    {
        const string Pin="8e7ae7cb2b6d27c48f465635d000aa4a5004cbc21cf5777b681f7369c414ccc2";
        const long Free=1024L*1024*1024;
        const ulong First=WorkspaceTree.FirstNew;

        static WorkspaceLog OpenLog(string path,bool create=false,string pin=Pin)=>
            new(new FileStream(path,create?FileMode.CreateNew:FileMode.Open,FileAccess.ReadWrite,
                FileShare.None,1),pin,create);

        static Catalog Select(Session session,ulong? checkpoint=null,bool review=true)
        {
            var view=session.Inspect(session.Layout.Single(),checkpoint);
            var catalog=session.Read(view.Selection.Volumes.Single());
            if(review)Require(session.CheckSpace().Consistent,"workspace source space");
            return catalog;
        }

        static Node At(WorkspaceTree tree,string path)=>tree.Find(path)??throw new Exception("missing "+path);
        static byte[] Read(WorkspaceTree tree,Node node)
        {
            var result=new byte[checked((int)node.Length)];
            Require(tree.Read(node,0,result)==result.Length,"complete merged read");
            Require(tree.Read(node,node.Length,new byte[8])==0,"merged EOF");
            return result;
        }

        static void Refused(WorkspaceTree tree,int status,Action operation,string reason)
        {
            long before=tree.Generation;
            try{operation();}
            catch(WorkspaceRefused e)
            {
                Require(e.Status==status && tree.Generation==before,
                    $"{reason}, expected {status:X8} actual {e.Status:X8}, generation {before}/{tree.Generation}");
                return;
            }
            throw new Exception("workspace accepted "+reason);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Run(string root)
        {
            string path=Path.GetFullPath(Path.Combine(root,"fixtures","case_sensitive.img"));
            string folder=Directory.CreateDirectory(Path.Combine(root,"scratch",
                Guid.NewGuid().ToString("N"))).FullName;
            string Hash()=>Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
            Require(Hash()==Pin,"workspace test source pin");
            Console.WriteLine("LAB  workspace logs "+folder);
            string history=Path.Combine(folder,"history");
            long generation;
            ulong fileKey;
            var expected=new byte[65551];
            new Random(129).NextBytes(expected);
            byte[] shared;
            using(var session=Session.Image(path))
            using(var log=OpenLog(history,true))
            {
                var source=Select(session,review:false);
                Reject<InvalidDataException>(()=>new WorkspaceTree(source,log,()=>Free),"unchecked source");
                Require(session.CheckSpace().Consistent,"source allocation check");
                Reject<OperationCanceledException>(()=>new WorkspaceTree(source,log,()=>Free,new(true)),
                    "cancelled workspace rebuild");
                var tree=new WorkspaceTree(source,log,()=>Free);
                var original=Contents(source,"dir/file");
                shared=original.ToArray();
                var first=At(tree,@"\HardLink");
                var second=At(tree,@"\DIR\File");
                Require(first.Body==second.Body && first.Body.Links==2 && first.Key!=second.Key &&
                    first.Info.Key==first.Key,"shared body identity and canonical key");
                Require(tree.Find(@"\")==tree.Root && tree.Find("dir")==null &&
                    tree.Find(@"\dir\\file")==null && tree.Find(@"\dir\..\empty")==null,"path syntax");
                tree.Write(first,3,"edit"u8);
                "edit"u8.CopyTo(shared.AsSpan(3));
                Require(Read(tree,second).SequenceEqual(shared),"alias sees partial overwrite");
                tree.Basic(second,WorkspaceTree.Archive|2,123,234,345,456);
                Require(first.Info is {Attributes:34,Creation:123,Access:234,Write:345,Change:456},
                    "basic information shared");
                Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Rename(second,@"\hardlink",true),
                    "overwrite own alias");
                tree.Delete(first);
                Require(!first.Linked && second.Body.Links==1 && tree.Find(@"\hardlink")==null,
                    "deleted canonical slot only");
                tree.Write(second,0,"NEW"u8);
                "NEW"u8.CopyTo(shared);
                var replacement=tree.Create(@"\HARDLINK",false,0);
                tree.Write(replacement,0,"unrelated"u8);
                Require(replacement.Body!=second.Body && Read(tree,second).SequenceEqual(shared),
                    "reusing alias name creates independent file");
                Require(Contents(source,"dir/file").SequenceEqual(original) &&
                    Contents(source,"hardlink").SequenceEqual(original),"source aliases immutable");

                var a=tree.Create(@"\left",true,0);
                var b=tree.Create(@"\right",true,0);
                var nested=tree.Create(@"\left\sub",true,0);
                var f=tree.Create(@"\left\sub\orig",false,0);
                fileKey=f.Key;
                tree.Write(f,0,expected);
                tree.Rename(a,@"\right\Mixed",false);
                Require(f.Path==@"\right\Mixed\sub\orig" && At(tree,@"\RIGHT\mixed\SUB\ORIG")==f,
                    "moved subtree paths");
                Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Rename(b,@"\right\mixed\sub\loop",false),
                    "move parent beneath itself");
                Refused(tree,STATUS_DIRECTORY_NOT_EMPTY,()=>tree.Delete(nested),"nonempty directory");
                Refused(tree,STATUS_OBJECT_NAME_COLLISION,()=>tree.Create(@"\right\mIXed",true,0),
                    "case-insensitive conflict");
                var victim=tree.Create(@"\target",false,0);
                tree.Write(victim,0,"victim"u8);
                Refused(tree,STATUS_OBJECT_NAME_COLLISION,()=>tree.Rename(f,@"\TARGET",false),"replace not set");
                tree.Rename(f,@"\TARGET",true);
                Require(!victim.Linked && Read(tree,victim).SequenceEqual("victim"u8.ToArray()) &&
                    At(tree,@"\target")==f,"replaced handle retains distinct old bytes");
                Refused(tree,STATUS_DELETE_PENDING,()=>tree.Write(victim,0,[0]),"write to replaced handle");
                tree.Rename(f,@"\Target",false);
                Require(f.Name=="Target" && Read(tree,f).SequenceEqual(expected),"case-only rename");
                tree.Delete(nested);
                tree.Delete(a);
                tree.Delete(b);

                var empty=At(tree,@"\empty");
                var saved=tree.Create(@"\temp-save",false,0);
                tree.Write(saved,0,"save"u8);
                tree.Rename(saved,@"\empty",true);
                Require(!empty.Linked && saved.Key>=First && source.Find("empty")!.Length==0,
                    "replace a source name without changing the source");
                CheckRefusals(tree);
                generation=tree.Generation;
            }
            Reject<InvalidDataException>(()=>OpenLog(history,pin:new string('a',64)),"wrong workspace identity");

            using(var reopened=Session.Image(path))
            using(var log=OpenLog(history))
            {
                var tree=new WorkspaceTree(Select(reopened),log,()=>Free);
                Require(generation==tree.Generation && tree.Find(@"\right")==null &&
                    tree.Find(@"\temp-save")==null,"manifest generation and removed folders");
                var sharedName=At(tree,@"\dir\file");
                Require(sharedName.Body.Links==1 && sharedName.Info.Key!=sharedName.Key &&
                    sharedName.Info is {Creation:123,Access:234,Attributes:34} &&
                    Read(tree,sharedName).SequenceEqual(shared),"surviving hardlink with deleted anchor");
                Require(Read(tree,At(tree,@"\hardlink")).SequenceEqual("unrelated"u8.ToArray()) &&
                    Read(tree,At(tree,@"\Empty")).SequenceEqual("save"u8.ToArray()),"new files shadow old slots");
                var file=At(tree,@"\target");
                Require(file.Path==@"\Target" && file.Key==fileKey && Read(tree,file).SequenceEqual(expected),
                    "cross-directory replacement persisted");
                tree.Resize(file,65530);
                tree.Resize(file,expected.Length);
                expected.AsSpan(65530).Clear();
                Require(Read(tree,file).SequenceEqual(expected),"truncated contents never resurface");
                tree.Delete(sharedName);
                tree.Delete(file);
                var fresh=tree.Create(@"\target",false,0);
                Require(fresh.Key>fileKey && fresh.Length==0,"no key reuse");
                tree.Write(fresh,0,"session two"u8);
                generation=tree.Generation;
                tree.Catalog.Invalidate(new IOException("simulated media interruption"));
                Refused(tree,STATUS_DEVICE_NOT_CONNECTED,()=>tree.Create(@"\lost",false,0),"disconnected create");
                Refused(tree,STATUS_DEVICE_NOT_CONNECTED,()=>tree.Resize(fresh,0),"disconnected resize");
                Reject<IOException>(()=>Read(tree,fresh),"disconnected local read");
            }

            using(var resumed=Session.Image(path))
            using(var log=OpenLog(history))
            {
                var tree=new WorkspaceTree(Select(resumed),log,()=>Free);
                Require(tree.Generation==generation && tree.Find(@"\lost")==null && tree.Find(@"\dir\file")==null &&
                    Read(tree,At(tree,@"\target")).SequenceEqual("session two"u8.ToArray()),
                    "reopen after disconnect, last link deleted and new file retained");
                var directory=At(tree,@"\dir");
                tree.Rename(directory,@"\moved",false);
                var newDir=tree.Create(@"\dir",true,0);
                tree.Create(@"\dir\child",false,0);
                Require(newDir!=directory && At(tree,@"\moved\resourcefork").Parent==directory,
                    "source subtree and replacement folder isolated");
            }
            using(var resumed=Session.Image(path))
            using(var log=OpenLog(history))
            {
                var tree=new WorkspaceTree(Select(resumed),log,()=>Free);
                Require(At(tree,@"\moved\resourcefork").Body.Source!=null &&
                    At(tree,@"\dir\child").Body.Source==null && tree.Find(@"\moved\file")==null,
                    "rebuild source subtree and replacement folder");
            }
            Boundaries(path,folder);
            CorruptGraphs(path,folder);
            DepthLimits(path,folder);
            Require(Hash()==Pin,"source bytes unchanged after all local changes");
            Console.WriteLine("PASS  WorkspaceTree, hardlinks, rename, restore, source and storage failures");
        }

        static void CheckRefusals(WorkspaceTree tree)
        {
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Delete(tree.Root),"root deletion");
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Create(@"\$Recycle.Bin",true,0),"reserved root");
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Create(@"\SYSTEM VOLUME INFORMATION",true,0),
                "reserved root alternate case");
            Refused(tree,STATUS_OBJECT_PATH_NOT_FOUND,()=>tree.Create(@"\absent\file",false,0),"missing parent");
            foreach(var name in new[]{@"\\double",@"\nul",@"\COM1.txt",@"\x:y",@"\bad.",@"\..",@"\x ",@"\dir\*"})
                Refused(tree,STATUS_OBJECT_NAME_INVALID,()=>tree.Create(name,false,0),"invalid name "+name);
            Refused(tree,STATUS_OBJECT_NAME_INVALID,()=>tree.Rename(At(tree,@"\target"),@"\\double",true),
                "double root separator");
            Require(tree.Find(@"\double")==null,"invalid path never aliases a valid root name");
            var node=tree.Create(@"\readonly",false,WorkspaceTree.ReadOnly);
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Write(node,0,[1]),"read-only write");
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Overwrite(node,0,true),"read-only overwrite");
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Delete(node),"read-only delete");
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Resize(node,50),"read-only resize");
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Rename(At(tree,@"\target"),node.Path,true),
                "replace read-only target");
            tree.Basic(node,WorkspaceTree.Archive,0,0,0,0);
            tree.Write(node,0,[9,8,7]);
            tree.Overwrite(node,0,true);
            Require(node.Length==0 && node.CanEdit,"explicit attribute change followed by overwrite");
            var blocked=At(tree,@"\symlink-file");
            Refused(tree,STATUS_FILE_CORRUPT_ERROR,()=>tree.Read(blocked,0,new byte[8]),"unsupported source read");
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Delete(blocked),"unsupported source removal");
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Basic(blocked,0,0,0,0,0),"unsupported source override");
            Refused(tree,STATUS_ACCESS_DENIED,()=>tree.Write(blocked,0,[1]),"unsupported source patch");
            Refused(tree,STATUS_INVALID_PARAMETER,()=>tree.Resize(node,-1),"negative length");
            Refused(tree,STATUS_FILE_TOO_LARGE,()=>tree.Write(node,long.MaxValue,[1]),"offset overflow");
            Refused(tree,STATUS_FILE_IS_A_DIRECTORY,()=>tree.Write(tree.Root,0,[1]),"directory write");
        }

        sealed class CommitFault(string path):FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,
            FileShare.None,1)
        {
            internal bool FailFlush,FailAppend;
            public override void Write(ReadOnlySpan<byte> bytes)
            {
                if(FailAppend)throw new IOException("synthetic append failure");
                base.Write(bytes);
            }
            public override void Flush(bool flushToDisk)
            {
                if(flushToDisk && FailFlush)throw new IOException("synthetic commit interruption");
                base.Flush(flushToDisk);
            }
        }

        static void Boundaries(string path,string folder)
        {
            using(var history=Session.Image(path))
            using(var log=OpenLog(Path.Combine(folder,"historical"),true))
            {
                var catalog=Select(history,3);
                Reject<InvalidDataException>(()=>new WorkspaceTree(catalog,log,()=>Free),"historical source");
            }
            using var session=Session.Image(path);
            var current=Select(session);
            string budget=Path.Combine(folder,"budget");
            using(var log=OpenLog(budget,true))
            {
                int calls=0;
                long space=Free;
                var tree=new WorkspaceTree(current,log,()=>++calls==2?0:space);
                var node=At(tree,@"\dir\file");
                var old=Read(tree,node);
                Refused(tree,STATUS_DISK_FULL,()=>tree.Write(node,0,"pending"u8),"out of space after append");
                Require(tree.Failed && log.Faulted && tree.Generation==0 && Read(tree,node).SequenceEqual(old),
                    "late refusal locks the instance without publishing the failed write");
                Refused(tree,STATUS_DEVICE_NOT_CONNECTED,()=>tree.Delete(node),"refuse after orphaned append");
            }
            using(var log=OpenLog(Path.Combine(folder,"preflight-budget"),true))
            {
                var tree=new WorkspaceTree(current,log,()=>0);
                var node=At(tree,@"\dir\file");
                var old=Read(tree,node);
                Refused(tree,STATUS_DISK_FULL,()=>tree.Write(node,0,"pending"u8),"preflight refusal");
                Require(!tree.Failed && Read(tree,node).SequenceEqual(old),"clean refusal keeps the tree available");
                Refused(tree,STATUS_DISK_FULL,()=>tree.Create(@"\never",false,0),"no space for metadata");
                Refused(tree,STATUS_DISK_FULL,()=>tree.Rename(node,@"\moved",false),"no space for move");
                Refused(tree,STATUS_DISK_FULL,()=>tree.Delete(node),"no space for deletion");
                Require(tree.Find(@"\never")==null && tree.Find(@"\moved")==null && node.Linked,
                    "disk-full tree unchanged");
            }
            using(var log=OpenLog(budget))
            {
                var tree=new WorkspaceTree(current,log,()=>Free);
                Require(log.RecoveredTailBytes>0 && tree.Generation==0 &&
                    Read(tree,At(tree,@"\dir\file")).SequenceEqual(Contents(current,"dir/file")),
                    "detached append ignored on restart");
                tree.Create(@"\recovered",false,0);
            }

            string append=Path.Combine(folder,"append");
            var writer=new CommitFault(append);
            using(var log=new WorkspaceLog(writer,Pin,true))
            {
                var tree=new WorkspaceTree(current,log,()=>Free);
                var node=tree.Create(@"\file",false,0);
                writer.FailAppend=true;
                Reject<IOException>(()=>tree.Write(node,0,[1,2,3]),"interrupted data append");
                Require(tree.Failed && tree.Generation==1 && node.Length==0,"append failure terminates tree");
                Refused(tree,STATUS_DEVICE_NOT_CONNECTED,()=>tree.Delete(node),"terminal append");
            }
            using(var log=OpenLog(append))
            {
                var tree=new WorkspaceTree(current,log,()=>Free);
                Require(!tree.Failed && tree.Generation==1 && At(tree,@"\file").Length==0,
                    "reopen after interrupted data append");
            }

            string fault=Path.Combine(folder,"fault");
            var file=new CommitFault(fault);
            using(var log=new WorkspaceLog(file,Pin,true))
            {
                var tree=new WorkspaceTree(current,log,()=>Free);
                tree.Create(@"\before",false,0);
                file.FailFlush=true;
                Reject<IOException>(()=>tree.Create(@"\after",false,0),"interrupted snapshot");
                Require(tree.Failed && tree.Generation==1 && tree.Find(@"\after")==null,
                    "failed flush leaves prior namespace");
                Refused(tree,STATUS_DEVICE_NOT_CONNECTED,()=>tree.Delete(At(tree,@"\before")),"terminal commit");
            }
            using(var log=OpenLog(fault))
            {
                var tree=new WorkspaceTree(current,log,()=>Free);
                Require(tree.Generation==1 && log.RecoveredTailBytes>0 &&
                    tree.Find(@"\before")!=null && tree.Find(@"\after")==null,"fresh reopen after flush failure");
            }

            string interrupted=Path.Combine(folder,"disconnect");
            using(var log=OpenLog(interrupted,true))
            {
                long Disconnect()
                {
                    current.Invalidate(new IOException("source lost during free-space check"));
                    return Free;
                }
                var tree=new WorkspaceTree(current,log,Disconnect);
                Refused(tree,STATUS_DEVICE_NOT_CONNECTED,()=>tree.Create(@"\racing",false,0),"lost before commit");
                Require(current.Faulted && tree.Find(@"\racing")==null,"disconnected create never published");
            }
            using(var reopened=Session.Image(path))
            using(var log=OpenLog(interrupted))
            {
                var tree=new WorkspaceTree(Select(reopened),log,()=>Free);
                Require(tree.Generation==0 && tree.Find(@"\racing")==null,"no phantom create on reopen");
            }
        }

        static void DepthLimits(string path,string folder)
        {
            using var session=Session.Image(path);
            var catalog=Select(session);
            using var log=OpenLog(Path.Combine(folder,"depth"),true);
            void Chain(int depth,int width)
            {
                var names=new WorkspaceName[depth];
                var contents=new WorkspaceContent[depth];
                for(int i=0;i<depth;i++)
                {
                    ulong key=First+(ulong)i;
                    names[i]=new(key,i==0?1:key-1,new string('d',width),true,false);
                    contents[i]=new(key,WorkspaceTree.Directory,0,0,0,0,null);
                }
                log.Commit(new WorkspaceManifest(First+(ulong)depth,names,contents).Encode());
            }
            Chain(257,1);
            Reject<InvalidDataException>(()=>new WorkspaceTree(catalog,log,()=>Free),"excessive depth");
            Chain(128,255);
            Reject<InvalidDataException>(()=>new WorkspaceTree(catalog,log,()=>Free),"excessive path length");
            Chain(256,1);
            var tree=new WorkspaceTree(catalog,log,()=>Free);
            string deepest=string.Concat(Enumerable.Repeat(@"\d",256));
            var leaf=At(tree,deepest);
            var top=At(tree,@"\d");
            Refused(tree,STATUS_NAME_TOO_LONG,()=>tree.Create(deepest+@"\file",false,0),"below max depth");
            Refused(tree,STATUS_NAME_TOO_LONG,()=>tree.Rename(top,@"\dir\under",false),"subtree too deep");
            Require(At(tree,deepest)==leaf && tree.Find(@"\dir\under")==null,"deep subtree unchanged");
        }

        static void CorruptGraphs(string path,string folder)
        {
            using var session=Session.Image(path);
            var catalog=Select(session);
            string file=Path.Combine(folder,"invalid");
            using var log=OpenLog(file,true);
            var source=new WorkspaceTree(catalog,log,()=>Free);
            var dir=At(source,@"\dir");
            var anchor=At(source,@"\hardlink");
            var second=At(source,@"\dir\file");
            var offline=At(source,@"\symlink-file");
            void RejectMerge(string reason,WorkspaceName[] names,params WorkspaceContent[] contents)
            {
                // All manifests pass their own format checks and are committed
                // with valid digests. It is the source merge that must reject.
                var manifest=new WorkspaceManifest(First+2,names,contents);
                log.Commit(manifest.Encode());
                long before=log.Generation;
                Reject<InvalidDataException>(()=>new WorkspaceTree(catalog,log,()=>Free),reason);
                Require(log.Generation==before,"invalid merge did not write a correction");
            }
            WorkspaceContent Folder(ulong id)=>new(id,WorkspaceTree.Directory,0,0,0,0,null);
            RejectMerge("new directory cycle",[new(First,First+1,"cycle",true,false),
                new(First+1,First,"parent",true,false)],Folder(First),Folder(First+1));
            RejectMerge("source self-parent",[new(dir.Key,dir.Key,"loop",true,false)]);
            RejectMerge("child under deleted source",[new(dir.Key,0,"",true,true)]);
            RejectMerge("absent source slot",[new(9000,1,"missing",false,false)]);
            RejectMerge("absent parent",[new(First,9000,"lost",true,false)],Folder(First));
            RejectMerge("not a folder",[new(First,second.Key,"lost",true,false)],Folder(First));
            RejectMerge("directory type mismatch",[new(dir.Key,1,"dir",false,false)]);
            RejectMerge("alias name collides with registered slot",[new(First,1,"HARDLINK",true,false)],Folder(First));
            RejectMerge("deleted only anchor with second link missing",
                [new(anchor.Key,0,"",false,true),new(second.Key,0,"",false,true)],anchor.Info);
            RejectMerge("content indexed by secondary link",[],anchor.Info with{Key=second.Key});
            RejectMerge("source inheritance overflow",[],anchor.Info with{Data=WorkspaceData.Original(anchor.Length+1)});
            RejectMerge("unknown source content",[],anchor.Info with{Key=9001});
            RejectMerge("unavailable source",[new(offline.Key,0,"",false,true)]);
            RejectMerge("reserved root name",[new(First,1,"$recycle.bin",true,false)],Folder(First));
            RejectMerge("invalid time",[],dir.Info with{Creation=ulong.MaxValue});
            RejectMerge("invalid attributes",[],dir.Info with{Attributes=WorkspaceTree.Normal});
            RejectMerge("source folder replaced by content",[],anchor.Info with{Key=dir.Key});
        }
    }
}

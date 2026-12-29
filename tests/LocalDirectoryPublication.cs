using System.IO.Pipes;
using Apfs.Mount;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void LocalDirectoryPublication()
    {
        using var image=Fresh(4,[],static (_,_,_)=>throw new InvalidOperationException());
        var catalog=InspectFresh(image);
        using var pipe=new AnonymousPipeServerStream(PipeDirection.Out);
        ContinuationFile Memory()=>new(new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(),ownsHandle:false));
        string id=new('B',64);
        const int budget=256;

        foreach(string op in new[]{"create","delete","rename","replace"})
        foreach(int barrier in new[]{0,1,2})
        {
            var file=Memory();
            using var log=new WorkspaceLog(file,id,true);
            var tree=new WorkspaceTree(catalog,log,()=>1L<<30);
            var admission=new BlankVolumeAdmission(budget,standalone:true);
            ulong next=WorkspaceTree.FirstNew;
            WorkspaceTree.Node Add(string path,bool folder=false)
            {
                var item=tree.Create(path,folder,0);
                Require(item.Key==next++,"fresh local key");
                return item;
            }
            // Rebuild a reference manifest from the live tree, independent
            // of the private tables and their insertion order.
            byte[] Walk(WorkspaceTree view)
            {
                var names=new List<WorkspaceName>();
                var values=new List<WorkspaceContent>();
                void Visit(WorkspaceTree.Node node)
                {
                    if(node.Parent!=null)names.Add(new(node.Key,node.Parent.Key,node.Name,node.Folder,false));
                    values.Add(node.Info);
                    if(node.Children!=null)foreach(var child in node.Children.Values)Visit(child);
                }
                Visit(view.Root);
                return new WorkspaceManifest(next,names.ToArray(),values.ToArray()).Encode();
            }
            void Check()
            {
                var actual=Walk(tree);
                var manifest=WorkspaceManifest.Decode(actual);
                Require(actual.AsSpan().SequenceEqual(log.Metadata) && tree.LocalItems==manifest.Names.Length &&
                    tree.AdmissionSpace!.Value.RemainingBytes==admission.Check(manifest),"exact directory and quota");
            }

            // Bind after using a free dictionary slot and touching the root.
            var old=Add(@"\retire");
            Add(@"\right",true);
            tree.Delete(old);
            var left=Add(@"\left",true);
            var peer=Add(@"\right\final.jpg");
            tree.Write(peer,0,[5]);
            tree.Bind(admission);
            Check();
            var item=Add(@"\left\staging.jpg");
            tree.Write(item,0,[7,8]);
            tree.Rename(left,@"\LEFT",false);
            tree.Basic(left,WorkspaceTree.Hidden,0,0,0,0);
            Check();
            // Rejected rows must not consume either a key or a path.
            long start=log.FileBytes;
            Reject<WorkspaceRefused>(()=>tree.Create("\\cafe\u0301.jpg",false,0),"nonportable name");
            Reject<WorkspaceRefused>(()=>tree.Rename(item,peer.Path,false),"rename conflict");
            Require(log.FileBytes==start && !tree.Failed,"declines append nothing");
            Check();

            long generation=tree.Generation;
            var committed=Walk(tree);
            var beforeSpace=tree.AdmissionSpace;
            int flushed=0;
            file.Barrier=()=>
            {
                Require(Walk(tree).AsSpan().SequenceEqual(committed) && tree.AdmissionSpace==beforeSpace,
                    "old namespace during both barriers");
                if(++flushed==barrier)throw new IOException("Simulated directory flush failure.");
            };
            void Edit()
            {
                switch(op)
                {
                    case "create":Add(@"\new");break;
                    case "delete":tree.Delete(item);break;
                    case "rename":tree.Rename(item,@"\right\moved.jpg",false);break;
                    case "replace":tree.Rename(item,peer.Path,true);break;
                }
            }
            if(barrier==0)
            {
                Edit();
                file.Barrier=null;
                Require(flushed==2 && tree.Generation==generation+1,"publish after two successful flushes");
                Check();
                log.VerifyCommitted();
            }
            else
            {
                Reject<IOException>(Edit,"interrupted "+op);
                Require(flushed==barrier && tree.Failed && tree.Generation==generation &&
                    tree.AdmissionSpace==beforeSpace && Walk(tree).AsSpan().SequenceEqual(committed),
                    "no partial directory or quota changes");
                if(op=="create" && barrier==2)next++;
            }
            byte[] bytes=new byte[checked((int)file.Length)];
            file.Position=0;
            file.ReadExactly(bytes.AsSpan());
            var copy=Memory();
            copy.Write(bytes);
            using var reopened=new WorkspaceLog(copy,id,false);
            var result=new WorkspaceTree(catalog,reopened,()=>1L<<30);
            bool after=barrier!=1;
            Require(reopened.Generation==generation+(after?1:0) && (reopened.RecoveredTailBytes>0)==!after &&
                Walk(result).AsSpan().SequenceEqual(reopened.Metadata),"complete replay after "+op);
            var source=result.Find(@"\LEFT\staging.jpg");
            var final=result.Find(@"\right\final.jpg")!;
            var moved=result.Find(@"\right\moved.jpg");
            bool replaced=after && op=="replace";
            byte[] read=new byte[2];
            Require((result.Find(@"\new")!=null)==(after && op=="create") &&
                (source!=null)==(!after || op=="create") && (moved!=null)==(after && op=="rename") &&
                final.Key==(replaced?item.Key:peer.Key) && result.Read(final,0,read)==(replaced?2:1) &&
                read[0]==(replaced?7:5) && read[1]==(replaced?8:0),"replay links and content for "+op);
            if(after)
            {
                result.Bind(new BlankVolumeAdmission(budget,standalone:true));
                result.Write(final,0,[9]);
                reopened.VerifyCommitted();
                Require(result.Read(final,0,read)==(replaced?2:1) && read[0]==9,"write after replay");
            }
        }
    }
}

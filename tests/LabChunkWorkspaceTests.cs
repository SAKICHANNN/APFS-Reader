using Apfs.Reader.Transactions;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkWorkspaceTests(string output)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((output=="artifacts" || output==artifacts) && DriverLabLocation.Allowed(project) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"local chunk-workspace tests only");
        using var art=new InputPath(artifacts);
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName);
        string folder=CycleCases.CreateWorkspaceDirectory();
        using var work=new InputPath(folder);
        Console.WriteLine("CHUNKWORK  "+folder);
        var layout=ChunkLayout.For(65536);
        using var blank=Fresh(layout.MiB,[],(_,_,_)=>throw new InvalidOperationException("unexpected source data"));
        layout.ValidateBlank(blank);
        var catalog=InspectFresh(blank);
        // A synthetic binding for this verified in-memory recipe. Session's
        // product identity remains restricted to an opened flat ImageSource.
        byte[] header=new byte[4096];
        blank.Read(0,header);
        string binding=Convert.ToHexString(SHA256.HashData(header));
        WorkspaceFileGuard NewLog()=>WorkspaceFileGuard.Open(Path.Combine(folder,Guid.NewGuid().ToString("N")+".apfswork"),true);
        WorkspaceTree Tree(WorkspaceLog log)=>new(catalog,log,static ()=>16L<<30);

        const long end=4L<<30;
        const ulong T=FreshTime;
        ulong epoch=(ulong)DateTime.UnixEpoch.ToFileTimeUtc(),stamp=epoch+T/100;
        static byte[] Read(ChunkItem item,long at,int count)
        {
            var bytes=new byte[count];
            bytes.AsSpan().Fill(0xda);
            Require(item.Read!(at,bytes)==count,"exact range read");
            return bytes;
        }
        using(var guard=NewLog())
        using(var log=new WorkspaceLog(guard.Stream,binding,true))
        {
            var tree=Tree(log);
            tree.Bind(new BlankVolumeAdmission(layout.VolumeWidth-16));
            ChunkWorkspace Take(ChunkWorkspace? prior=null,bool flush=false)=>
                ChunkWorkspace.CaptureVerified(layout,catalog,binding,tree,guard,prior,fileFlush:flush);
            var initial=Take();
            Require(initial.Generation==0 && initial.NextObjectId==16 && initial.Items.Length==0,"empty initial workspace");
            var file=tree.Create(@"\original",false,0);
            tree.Write(file,65534,"abcd"u8);
            tree.Write(file,end-4,"ABCDEFGH"u8);
            tree.Resize(file,end+73);
            tree.Basic(file,WorkspaceTree.Archive,stamp,stamp+3,stamp+1,stamp+2);
            ulong fileId=16;
            long allocated=GC.GetAllocatedBytesForCurrentThread();
            var first=Take(initial);
            allocated=GC.GetAllocatedBytesForCurrentThread()-allocated;
            var old=first.Items.Single();
            Require(allocated<8L<<20 && log.FileBytes<1L<<20 && old.Length==end+73 && first.NextObjectId==17 &&
                old.Id==fileId && old.Parent==2 && old.Name=="original" && old.Created==T && old.Modified==T+100 &&
                old.Changed==T+200 && old.Accessed==T+300 && first.Generation==log.Generation &&
                first.Receipt.Sha256==log.Fingerprint,"file identity, timestamps and bounded capture");
            Console.WriteLine($"CHUNKWORK  payload={old.Length} log={log.FileBytes} allocated={allocated}");
            Require(Read(old,end-4,8).AsSpan().SequenceEqual("ABCDEFGH"u8) &&
                Read(old,65534,4).AsSpan().SequenceEqual("abcd"u8) &&
                !Read(old,end/2,65539).AsSpan().ContainsAnyExcept((byte)0),"two cross-page patches and sparse hole");
            var external=first.Items;
            external[0]=old with{Name="mutated"};
            Require(first.Items.Single().Name=="original","detached entries");
            var cat=ChunkCatalog.Build(layout,2,T,T+1,null,first.Items);
            var folderNode=tree.Create(@"\folder",true,WorkspaceTree.Archive);
            tree.Rename(file,@"\folder\moved",false);
            tree.Resize(file,end-2);
            tree.Resize(file,end+73);
            tree.Write(file,65535,"new"u8);
            tree.Create(@"\empty",false,0);
            var second=Take(first);
            var moved=second.Items.Single(x=>x.Name=="moved");
            var empty=second.Items.Single(x=>x.Name=="empty");
            Require(second.Items.Single(x=>x.Name=="folder") is {Read:null,Id:17,Parent:2} &&
                moved.Id==old.Id && moved.Parent==17 && empty is {Id:18,Length:0,Read:not null} &&
                Read(empty,0,0).Length==0 && second.NextObjectId==19 && first.NextObjectId==17,
                "stable IDs, later parent and empty file semantics");
            Require(Read(moved,end-4,8).AsSpan().SequenceEqual("AB\0\0\0\0\0\0"u8) &&
                Read(moved,65534,4).AsSpan().SequenceEqual("anew"u8) &&
                Read(old,end-4,8).AsSpan().SequenceEqual("ABCDEFGH"u8) &&
                Read(old,65534,4).AsSpan().SequenceEqual("abcd"u8),"truncate, extension and immutable prior data");
            var next=ChunkCatalog.Build(layout,3,T,T+2,cat,second.Items);
            using var pageRoot=ChunkPageView.Blank(layout.MiB,Guid.NewGuid(),Guid.NewGuid(),"output",T);
            using var view=pageRoot.Overlay(new Dictionary<int,byte[]>(),next.Extents);
            var check=new byte[8];
            view.Read(layout.Offset(next.Extents.Single().Block)+end-4,check);
            Require(check.AsSpan().SequenceEqual("AB\0\0\0\0\0\0"u8),"extent addresses above 4 GiB");
            check.AsSpan().Fill(1);
            Reject<ArgumentOutOfRangeException>(()=>moved.Read!(end+72,check),"past EOF");
            Require(!check.AsSpan().ContainsAnyExcept((byte)0),"failed stream read clears output");

            file.DeletePending=true;
            Reject<InvalidDataException>(()=>Take(second),"pending final drain");
            Require(Take(second,true).Items.Single(x=>x.Name=="moved").Id==fileId,"file flush keeps reversible deletion");
            file.DeletePending=false;
            var original=file.Info;
            file.Body.Item=original with {Access=stamp+50};
            Reject<InvalidDataException>(()=>Take(second),"uncommitted metadata");
            file.Body.Item=original;
            tree.Delete(file);
            tree.Delete(folderNode);
            var deleted=Take(second);
            tree.Create(@"\original",false,0);
            var recreated=Take(deleted);
            Require(recreated.Items.Single(x=>x.Name=="original").Id==19 && recreated.NextKey>deleted.NextKey &&
                recreated.NextObjectId==20 && deleted.NextObjectId==19 &&
                Read(old,end-4,8).AsSpan().SequenceEqual("ABCDEFGH"u8),"delete and recreate without resurrection");
            using var other=NewLog();
            Reject<InvalidDataException>(()=>ChunkWorkspace.CaptureVerified(layout,catalog,binding,tree,other),
                "wrong guard");
            using var secondLog=new WorkspaceLog(other.Stream,binding,true);
            Reject<InvalidDataException>(()=>ChunkWorkspace.CaptureVerified(layout,catalog,binding,Tree(secondLog),other,initial),
                "same identity but different log");
            Reject<InvalidDataException>(()=>ChunkWorkspace.CaptureVerified(layout,catalog,new string('0',64),tree,guard),
                "source binding");
            Reject<InvalidDataException>(()=>ChunkWorkspace.CaptureVerified(ChunkLayout.For(192),catalog,binding,tree,guard),
                "wrong geometry");
            Reject<OperationCanceledException>(()=>ChunkWorkspace.CaptureVerified(layout,catalog,binding,tree,guard,
                cancel:new(true)),"cancel before snapshot");
            log.Dispose();
            check.AsSpan().Fill(0x5a);
            Reject<InvalidDataException>(()=>old.Read!(end/2,check),"closed log despite sparse hole");
            Require(!check.AsSpan().ContainsAnyExcept((byte)0),"unavailable stream cleared");
        }

        // A new seal over earlier bytes must not authorize reusing an ID
        // retired in the last accepted conversion, even on the same log.
        using(var guard=NewLog())
        using(var log=new WorkspaceLog(guard.Stream,binding,true))
        {
            var tree=Tree(log);
            var node=tree.Create(@"\first",false,0);
            byte[] prior=log.Metadata!;
            var live=ChunkWorkspace.CaptureVerified(layout,catalog,binding,tree,guard);
            tree.Delete(node);
            var deleted=ChunkWorkspace.CaptureVerified(layout,catalog,binding,tree,guard,live);
            void RejectRevision(byte[] bytes,ChunkWorkspace previous,string reason)
            {
                log.Commit(bytes);
                var replay=Tree(log);
                Reject<InvalidDataException>(()=>ChunkWorkspace.CaptureVerified(layout,catalog,binding,
                    replay,guard,previous),reason);
            }
            RejectRevision(prior,deleted,"retired workspace key");
            RejectRevision(new WorkspaceManifest(WorkspaceTree.FirstNew,[],[]).Encode(),deleted,"key rollback");
            RejectRevision(new WorkspaceManifest(live.NextKey,[new(node.Key,1,"folder",true,false)],
                [new(node.Key,WorkspaceTree.Directory,stamp,stamp,stamp,stamp,null)]).Encode(),live,"changed object type");
        }
        using(var other=Fresh(layout.MiB,[NewItem(16,2,"foreign",0)],(_,_,_)=>throw new IOException()))
        using(var guard=NewLog())
        using(var log=new WorkspaceLog(guard.Stream,binding,true))
        {
            var source=InspectFresh(other);
            var tree=new WorkspaceTree(source,log,static ()=>1L<<30);
            Reject<InvalidDataException>(()=>ChunkWorkspace.CaptureVerified(layout,source,binding,tree,guard),
                "nonempty source forbidden even with matching claimed identity");
        }

        void Bad(string reason,Action<WorkspaceTree,WorkspaceLog> change)
        {
            using var guard=NewLog();
            using var log=new WorkspaceLog(guard.Stream,binding,true);
            var tree=Tree(log);
            change(tree,log);
            Reject<InvalidDataException>(()=>ChunkWorkspace.CaptureVerified(layout,catalog,binding,tree,guard),reason);
        }
        Bad("unsupported attributes",(t,_)=>t.Create(@"\hidden",false,2));
        Bad("non-NFC name",(t,_)=>t.Create("\\e\u0301",false,0));
        Bad("unrepresentable time",(t,_)=>t.Basic(t.Create(@"\early",false,0),uint.MaxValue,1,0,0,0));
        Bad("bad root time",(t,_)=>t.Basic(t.Root,uint.MaxValue,stamp+30,0,0,0));
        Bad("over slot budget",(t,_)=>t.Resize(t.Create(@"\huge",false,0),layout.Length));
        Bad("external file",(t,l)=>l.Commit(new WorkspaceManifest(WorkspaceTree.FirstNew,
            [new(2,1,"source",false,false)],[new(2,WorkspaceTree.Normal,stamp,stamp,stamp,stamp,WorkspaceData.Original(73))]).Encode()));
        Bad("uncommitted tail",(_,l)=>l.Append("orphan"u8));
        using(var guard=NewLog())
        using(var log=new WorkspaceLog(guard.Stream,binding,true))
        {
            var tree=Tree(log);
            var node=tree.Create(@"\late",false,0);
            tree.Write(node,65535,"cross"u8);
            var saved=ChunkWorkspace.CaptureVerified(layout,catalog,binding,tree,guard);
            // Only a freshly created synthetic log, on the exclusive handle.
            var stream=guard.Stream;
            long at=node.Info.Data!.PageIndex[1].Offset+100;
            stream.Position=at;
            int old=stream.ReadByte();
            Require(old>=0,"inside private log");
            stream.Position=at;
            stream.WriteByte((byte)(old^1));
            stream.Flush(true);
            var bytes=new byte[5];
            Reject<InvalidDataException>(()=>saved.Items.Single().Read!(65535,bytes),"late corruption in second page");
            Require(log.Faulted && !bytes.AsSpan().ContainsAnyExcept((byte)0),"no partial data after late block failure");
        }
        Console.WriteLine($"PASS  {count-before} frozen chunk workspace checks");
    }
}

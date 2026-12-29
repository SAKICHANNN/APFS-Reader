using Apfs.Reader.Transactions;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkAdmissionTests(string output)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((output=="artifacts" || output==artifacts) && DriverLabLocation.Allowed(project) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"local chunk admission tests only");
        using var art=new InputPath(artifacts);
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName);
        string folder=CycleCases.CreateWorkspaceDirectory();
        using var pin=new InputPath(folder);
        Console.WriteLine("CHUNKADMIT  "+folder);
        long bytes=0;
        foreach(int mib in new[]{192,512,1024,4096,16384,65536})
            bytes+=CycleCases.ExerciseAdmission(folder,mib);
        Require(bytes<6L<<20,"small synthetic logs");
        Console.WriteLine($"PASS  {count-before} multi-chunk admission checks, logs={bytes}");
    }

    static partial class CycleCases
    {
        internal static long ExerciseAdmission(string folder,int mib)
        {
            const int page=4096;
            const ulong first=WorkspaceTree.FirstNew,created=FreshTime+1000;
            var layout=ChunkLayout.For(mib);
            using var blank=Fresh(mib,[],(_,_,_)=>throw new IOException("unexpected original data"));
            layout.ValidateBlank(blank);
            var catalog=InspectFresh(blank);
            byte[] header=new byte[page];
            blank.Read(0,header);
            string id=Convert.ToHexString(SHA256.HashData(header));
            WorkspaceFileGuard NewGuard()=>WorkspaceFileGuard.Open(Path.Combine(folder,Guid.NewGuid().ToString("N")+".apfswork"),true);
            using var guard=NewGuard();
            using var log=new WorkspaceLog(guard.Stream,id,true);
            log.StartFingerprint();
            var tree=new WorkspaceTree(catalog,log,static ()=>1L<<30);
            if(mib==192)
                Reject<InvalidDataException>(()=>ChunkAdmission.Bind(ChunkLayout.For(512),tree),"wrong geometry");
            var policy=ChunkAdmission.Bind(layout,tree);
            long capacity=(long)(layout.VolumeWidth-16)*page;
            Require(policy.CapacityBytes==capacity && tree.AdmissionSpace==(capacity,capacity),"fresh quota");
            ChunkWorkspace? prior=null;
            ChunkCatalog? published=null;
            ChunkCatalog Confirm()
            {
                var now=ChunkWorkspace.CaptureVerified(layout,catalog,id,tree,guard,prior);
                long xid=(published?.Xid??1)+1;
                var result=ChunkCatalog.Build(layout,xid,created,created+(ulong)xid,published,now.Items);
                long remaining=capacity-((long)result.Catalog.DataBlocks+result.Items.Count)*page;
                Require(result.NextObjectId==now.NextObjectId && remaining>=0 &&
                    tree.AdmissionSpace==(capacity,remaining) && now.Generation==log.Generation,
                    "admission, captured identity and actual catalog quota agree");
                prior=now;
                published=result;
                return result;
            }
            ulong t=WorkspaceTree.Now;
            var proposed=new WorkspaceManifest(first+1,[new(first,1,"probe",true,false)],
                [new(first,WorkspaceTree.Directory,t,t,t,t,null)]);
            Require(policy.Check(proposed)==capacity-page && tree.Generation==0 &&
                tree.AdmissionSpace==(capacity,capacity),"probes do not reserve space");
            Denied(tree,STATUS_INVALID_PARAMETER,()=>policy.Check(new(first+1,
                [new(first,1,"external",false,false)],
                [new(first,WorkspaceTree.Normal,t,t,t,t,WorkspaceData.Original(73))])));
            var body=tree.Create(@"\body",false,0);
            var dir=tree.Create(@"\dir",true,WorkspaceTree.Archive);
            var small=tree.Create(@"\dir\odd",false,WorkspaceTree.Normal);
            var empty=tree.Create(@"\empty",false,0);
            tree.Write(small,page,[7]);
            long limit=capacity-6L*page; // four names and two short-file pages
            tree.Resize(body,limit-1);
            tree.Write(body,limit-1,[0x4a]);
            var full=Confirm();
            Require(body.Key==first && full.Items.Single(i=>i.Name=="body").Id==16 &&
                full.Catalog.DataBlocks==(ulong)(layout.VolumeWidth-16-4) &&
                tree.AdmissionSpace==(capacity,0L),"rounded files fill exact slot");
            if(mib>=16384)Require(limit>int.MaxValue,"large volume supports a stream above 2 GiB");
            if(mib==65536)
            {
                Require(limit>2L*uint.MaxValue,"largest stream above 8 GiB");
                var current=WorkspaceManifest.Decode(log.Metadata!);
                var update=current.Contents.Single(c=>c.Key==body.Key);
                long position=guard.Stream.Position,spent=GC.GetAllocatedBytesForCurrentThread();
                long free=0;
                for(int i=0;i<1024;i++)free|=policy.CheckLength(current,update,limit-i);
                spent=GC.GetAllocatedBytesForCurrentThread()-spent;
                Require(free==0 && spent<65536 && position==guard.Stream.Position,
                    "steady length probes do not rebuild the manifest or touch payloads");
                Console.WriteLine($"CHUNKADMIT  lengthProbes=1024 allocated={spent}");
                Denied(tree,STATUS_INVALID_PARAMETER,()=>policy.CheckLength(current,update with
                    {Data=WorkspaceData.Original(1)},limit));
            }
            Denied(tree,STATUS_DISK_FULL,()=>tree.Resize(body,limit+1));
            Denied(tree,STATUS_DISK_FULL,()=>tree.Write(body,limit,[1]));
            Denied(tree,STATUS_DISK_FULL,()=>tree.Resize(body,long.MaxValue));
            Denied(tree,STATUS_DISK_FULL,()=>tree.Create(@"\extra",true,0));
            tree.Write(body,limit-1,[0x7f]);
            var replacement=Confirm();
            byte[] one=new byte[1];
            Require(replacement.Extents[0].Read(limit-1,one)==1 && one[0]==0x7f &&
                full.Extents[0].Read(limit-1,one)==1 && one[0]==0x4a,"old and new bytes at quota");
            var stale=prior!;
            tree.Rename(body,@"\dir\odd",true);
            var moved=Confirm();
            Require(tree.AdmissionSpace==(capacity,3L*page) && !small.Linked &&
                moved.Items.Single(i=>i.Name=="odd") is {Id:16,Parent:17},"full-volume replacement frees three pages");
            var replay=new WorkspaceTree(catalog,log,static ()=>1L<<30);
            Reject<InvalidDataException>(()=>ChunkAdmission.Bind(layout,replay,stale),"stale snapshot");
            ChunkAdmission.Bind(layout,replay,prior);
            Require(replay.AdmissionSpace==tree.AdmissionSpace,"admission survives verified replay");

            tree.Resize(body,limit-page);
            tree.Resize(body,limit+3L*page);
            Require(tree.AdmissionSpace==(capacity,0L),"use all freed pages");
            tree.Overwrite(body,0,true);
            tree.Delete(body);
            tree.Delete(empty);
            tree.Delete(dir);
            Require(Confirm().Items.Count==0 && tree.AdmissionSpace==(capacity,capacity),"delete restores capacity");
            Denied(tree,STATUS_INVALID_PARAMETER,()=>policy.Check(new(first,[],[])));
            Denied(tree,STATUS_INVALID_PARAMETER,()=>policy.Check(proposed with{NextKey=first+4}));
            Denied(tree,STATUS_INVALID_PARAMETER,()=>policy.Check(new(first+6,[],[])));
            var replacementFile=tree.Create(@"\body",false,0);
            Require(replacementFile.Key==first+4 && Confirm().Items.Single().Id==20,"never revive retired IDs");

            long otherBytes=0;
            if(mib==192)
            {
                Denied(tree,STATUS_NOT_SUPPORTED,()=>tree.Basic(replacementFile,1,0,0,0,0));
                Denied(tree,STATUS_NOT_SUPPORTED,()=>tree.Create(@"\hidden",false,2));
                Denied(tree,STATUS_OBJECT_NAME_INVALID,()=>tree.Create("\\e\u0301",false,0));
                Denied(tree,STATUS_NAME_TOO_LONG,()=>tree.Rename(replacementFile,"\\"+new string('x',121),false));
                ulong epoch=(ulong)DateTime.UnixEpoch.ToFileTimeUtc(),last=epoch+long.MaxValue/100;
                Denied(tree,STATUS_INVALID_PARAMETER,()=>tree.Basic(replacementFile,uint.MaxValue,epoch,0,0,0));
                Denied(tree,STATUS_INVALID_PARAMETER,()=>tree.Basic(replacementFile,uint.MaxValue,0,0,last+1,0));
                tree.Basic(replacementFile,WorkspaceTree.Archive,epoch+1,last,epoch+1,last);
                tree.Create(@"\13976149490633136",false,0);
                Denied(tree,STATUS_OBJECT_NAME_COLLISION,()=>tree.Create(@"\30014987371679333",false,0));
                string path="";
                for(int depth=1;depth<=32;depth++)tree.Create(path+=@"\d",true,0);
                Denied(tree,STATUS_NAME_TOO_LONG,()=>tree.Create(path+@"\deep",false,0));
                Require(Confirm().Items.Single(i=>i.Name=="body") is {Created:100,Accessed:9223372036854775800},
                    "exact time bounds and depth 32 accepted");

                using var pin=NewGuard();
                using var ledger=new WorkspaceLog(pin.Stream,id,true);
                ledger.StartFingerprint();
                var names=Enumerable.Range(0,1536).Select(i=>new WorkspaceName(first+(ulong)i,1,$"entry-{i:D4}",true,false)).ToArray();
                var contents=names.Select(n=>new WorkspaceContent(n.Key,WorkspaceTree.Directory,t,t,t,t,null)).ToArray();
                ledger.Commit(new WorkspaceManifest(first+1536,names,contents).Encode());
                var crowded=new WorkspaceTree(catalog,ledger,static ()=>1L<<30);
                ChunkAdmission.Bind(layout,crowded);
                Denied(crowded,STATUS_DISK_FULL,()=>crowded.Create(@"\overflow",false,0));
                crowded.Delete(crowded.Find(@"\entry-0000")!);
                crowded.Create(@"\replacement",false,0);
                var captured=ChunkWorkspace.CaptureVerified(layout,catalog,id,crowded,pin);
                var rebuilt=ChunkCatalog.Build(layout,2,created,created,null,captured.Items);
                Require(rebuilt.Items.Count==1536 && rebuilt.Catalog.Directories==1535 &&
                    crowded.AdmissionSpace==(capacity,capacity-1536L*page),"maximum admitted directory count");
                otherBytes+=ledger.FileBytes;

                using var high=NewGuard();
                using var exhausted=new WorkspaceLog(high.Stream,id,true);
                exhausted.StartFingerprint();
                exhausted.Commit(new WorkspaceManifest(first+((1UL<<60)-17),[],[]).Encode());
                var lastTree=new WorkspaceTree(catalog,exhausted,static ()=>1L<<30);
                ChunkAdmission.Bind(layout,lastTree);
                Denied(lastTree,STATUS_DISK_FULL,()=>lastTree.Create(@"\no-id",false,0));
                otherBytes+=exhausted.FileBytes;
            }
            Console.WriteLine($"CHUNKADMIT  {mib} MiB capacity={capacity} payload={limit} log={log.FileBytes+otherBytes}");
            return log.FileBytes+otherBytes;
        }
    }
}

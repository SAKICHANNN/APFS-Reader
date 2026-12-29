using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ActiveChunkContinuationTests()
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() && DriverLabLocation.Allowed(root) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(root,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local multi-chunk image tests");
        using var art=new InputPath(Path.Combine(root,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        Console.WriteLine("MULTI ACTIVE  "+folder.Folder);
        ChunkVolumeCases.ActiveContinuation(folder.Folder);
        Console.WriteLine($"PASS  {count-before} active multi-chunk continuation checks");
    }

    static partial class ChunkVolumeCases
    {
        internal static void ActiveContinuation(string folder)
        {
            string PathFor(string name)=>Path.Combine(folder,name+".apfs");
            static string Digest(string path)
            {
                using var input=File.OpenRead(path);
                return Convert.ToHexString(SHA256.HashData(input));
            }
            string source=PathFor("multi"),sha,key;
            var current=Create(192);
            try
            {
                for(int step=2;step<=10;step++)
                {
                    var next=Complex(current,step);
                    current.Dispose();
                    current=next;
                }
                sha=ImageFixture(source,current);
                key=current.HistoryKey(sha);
            }
            finally{current.Dispose();}
            var plan=NativeVolumes.InspectPrevious(source,sha);
            var proof=plan.Previous.Expected;
            Require(plan.MiB==192 && plan.Xid==10 && plan.NeedsHistoryKey && !plan.CanReplayHistory &&
                plan.CanContinueWith(key) && !plan.CanContinueWith(null),"history profile");
            string dest=PathFor("output");
            NativeVolumes.PreviewContinuation(plan,dest,key);
            Reject<NotSupportedException>(()=>NativeVolumes.PreviewContinuation(plan,dest),"no missing receipt");
            var request=NativeVolumes.ContinuationRequest(plan,dest,'T',key);
            var incoming=JsonSerializer.Deserialize<DriveRequest>(JsonSerializer.Serialize(request))!.Validate(true);
            Require(incoming.Previous==request.Previous && incoming.Images.Single()==source &&
                incoming.HistoryBytes==192L<<20,"round trip multi-chunk history binding");
            Reject<ArgumentException>(()=>(incoming with{HistoryBytes=4L<<20}).Validate(true),"wrong profile");
            using var session=Session.Image(source);
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"fresh allocation review");
            string binding=session.WorkspaceIdentity();
            var status=new DriveStatus{
                SessionId=Guid.NewGuid(),Letter='T',HostPid=Environment.ProcessId,StartedUtc=DateTimeOffset.UtcNow,
                SourceKind="image",SourceName=Path.GetFileName(source),VolumeName=proof.Label,
                ContainerId=proof.ContainerId,VolumeId=proof.VolumeId,VolumeSerialNumber=71,VolumeXid=10,
                Checkpoint=10,Partition=1,Capacity=proof.Bytes,ReadOnly=false,NativePreviousSha256=sha,
                NativeHistoryStartXid=10,WorkspaceGeneration=0,WorkspaceBytes=4096,WorkspaceFreeBytes=64L<<20
            };
            DriveStatus Run(string target,bool edit)
            {
                using var lease=ReopenSource.Open(source,proof);
                using var predecessor=lease.PrepareChunks(key);
                using var pin=WorkspaceFileGuard.Open(NativeVolumes.WorkspacePath(target),true);
                using var log=new WorkspaceLog(pin.Stream,binding,true);
                var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
                using var image=new ChunkActiveImage(target,session,tree,pin,predecessor,default);
                DriveStatus Describe(bool done)=>NativeVolumes.Describe(status with{
                    WorkspaceName=NativeVolumes.WorkspacePath(image.Name),
                    WorkspaceBytes=log.FileBytes,WorkspaceGeneration=log.Generation,
                    WorkspaceSha256=done?log.Fingerprint:null
                },image,tree,done);
                var ready=Describe(false);
                Require(image.State is {Xid:10,Generation:0} && image.State.Sha256==sha &&
                    !File.Exists(target) && ready.NativeHistoryKey==null &&
                    ready.NativeCapacityBytes==NativeVolumes.CapacityBytes(192) &&
                    NativeVolumes.Ready(NativeVolumes.ContinuationRequest(plan,target,'T',key),ready),
                    "no published output or credentials at activation");
                if(edit)
                {
                    tree.Rename(tree.Find(@"\图片\持久文件.bin")!,@"\目录\保存.bin",false);
                    var kept=tree.Find(@"\目录\保存.bin")!;
                    tree.Write(kept,65534,[8,7,6,5,4]);
                    tree.Delete(tree.Find(@"\图片\照片-037.jpg")!);
                    var first=tree.Create(@"\新增.bin",false,0);
                    tree.Write(first,0,[1,3,5,7,9]);
                    image.Flush(false);
                    var checkpoint=Describe(false);
                    Require(checkpoint.NativeXid==11 && checkpoint.NativeGeneration==tree.Generation &&
                        checkpoint.NativeSha256==null && checkpoint.NativeHistoryKey==null &&
                        !File.Exists(target),"first flush preserves unpublished state");
                    tree.Write(kept,2*MiB+31,[1,2,3,4]);
                    tree.Rename(first,@"\目录\新名称.bin",false);
                }
                image.Flush(false);
                image.Flush(true);
                var ended=Describe(true);
                Require(!File.Exists(target) && ended.NativeHistoryKey!=null &&
                    NativeVolumes.HasPublicationReceipt(ended) && ended.WorkspaceGeneration==tree.Generation &&
                    !NativeVolumes.Valid(ended with{NativeHistoryKey=null},true) &&
                    !NativeVolumes.Valid(ended with{NativeHistoryStartXid=11},true),"drained receipt");
                image.Commit();
                Reject<IOException>(()=>Digest(target),"published handle stays exclusive until the owner closes");
                image.Dispose();
                Require(File.Exists(target) && ended.NativeSha256==Digest(target) &&
                    ended.NativeVolumeId==proof.VolumeId && ended.NativeContainerId==proof.ContainerId,
                    "committed identity and contents");
                return ended;
            }
            string idle=PathFor("idle");
            var still=Run(idle,false);
            Require(still.NativeSha256==sha && still.NativeXid==10 && still.NativeGeneration==0 &&
                still.NativeHistoryKey==key,"idle exact file and key");
            var result=Run(dest,true);
            Require(result.NativeXid==12 && result.NativeGeneration>0 && result.NativeSha256!=sha &&
                result.NativeHistoryKey!=key && Digest(source)==sha && Digest(idle)==sha &&
                Digest(NativeVolumes.WorkspacePath(dest))==result.WorkspaceSha256,"two durable edits");
            var p=proof with{Xid=12,Sha256=result.NativeSha256!};
            using var check=ReopenSource.Open(dest,p);
            using var restored=check.PrepareChunks(result.NativeHistoryKey);
            var items=check.Catalog.Root.Descendants().ToDictionary(e=>e.Name);
            var big=items["保存.bin"];
            Require(big.IsFolder==false && big.ObjectId==19 && big.Parent==items["目录"] &&
                big.Length==2*MiB+35 && items["新名称.bin"].ObjectId==999 &&
                !items.ContainsKey("照片-037.jpg") && !items.ContainsKey("持久文件.bin") &&
                restored.Previous.NextObjectId==1000,"identity after moves and removal");
            var wanted=new byte[2*MiB+35];
            Pattern(10,0,wanted);
            new byte[]{8,7,6,5,4}.CopyTo(wanted,65534);
            new byte[]{1,2,3,4}.CopyTo(wanted,2*MiB+31);
            var actual=new byte[wanted.Length];
            check.Catalog.Read(big,0,actual);
            Require(actual.AsSpan().SequenceEqual(wanted),"cross-page writes, inherited data and extension");
            check.Verify();
        }
    }
}

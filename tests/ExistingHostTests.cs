using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingHostTests()
    {
        MountRuntime.Prepare();
        int start=count;
        string folder=ExistingScratch("existing-host-");
        WorkspaceCalls.BoundHost(folder,false);
        WorkspaceCalls.BoundHost(folder,true);
        Console.WriteLine($"PASS  {count-start} existing host binding checks without a mount");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void BoundHost(string folder,bool fold)
        {
            string prefix=Path.Combine(folder,fold?"folded":"sensitive");
            string input=prefix+"-input.apfs",destination=prefix+"-copy.apfs";
            string journal=NativeVolumes.WorkspacePath(destination);
            var seed=ExistingFixture(fold);
            WriteSeed(input,seed);

            static Catalog Select(Session host,ulong? xid=null)
            {
                var selected=host.Inspect(host.Layout.Single(),xid);
                var catalog=host.Read(selected.Selection.Volumes.Single());
                Require(host.CheckSpace().Consistent,"checked host selection");
                return catalog;
            }

            var data=ExistingBody(27,10001);
            string outputHash,logHash;
            using(var host=Session.Image(input))
            {
                var tree=Select(host);
                var identity=host.WorkspaceIdentity();
                using var pin=WorkspaceFileGuard.Open(journal,true);
                using var log=new WorkspaceLog(pin.Stream,identity,true);
                var live=new WorkspaceTree(tree,log,pin.AvailableBytes,imageAttributes:true);
                log.StartFingerprint();
                using var native=new ExistingActiveImage(destination,host,live,pin);
                Require(native.State is {Xid:4,Generation:0,WholeDigest:null} &&
                    native.SourceSha256==Convert.ToHexString(SHA256.HashData(seed)) &&
                    native.ContainerId==host.Active!.Container.Uuid && native.Volume==tree.Volume.Uuid &&
                    native.Name==Path.GetFileName(destination),"bound native state");
                var counters=new MountCounters();
                int stopped=0;
                var fs=new WorkspaceFileSystem(live,123,counters,_=>stopped++,pending:true,publish:native.Flush);
                Require(fs.Open(@"\empty",0,Edit,out _,out _,out _,out _)==STATUS_DEVICE_NOT_READY,
                    "no writes while pending");
                fs.Activate();
                Require(fs.Open(@"\empty",0,Edit,out var n,out var h,out _,out _)==0,"open accepted file");
                var pinned=GCHandle.Alloc(data,GCHandleType.Pinned);
                try
                {
                    Require(fs.Write(n,h,pinned.AddrOfPinnedObject(),0,(uint)data.Length,false,false,
                        out uint transferred,out _)==0 && transferred==data.Length,"dispatch all bytes");
                }
                finally{pinned.Free();}
                Require(fs.Flush(n,h,out _)==0 && native.State is {Xid:5,WholeDigest:null} &&
                    native.State.Generation==log.Generation && !File.Exists(destination),"active private copy");
                fs.Cleanup(n,h,@"\empty",CleanupSetLastWriteTime);
                fs.Close(n,h);
                Require(fs.Drain() && stopped==0 && counters.Errors==0 &&
                    native.State.Generation==log.Generation && native.State.Xid==6 && !File.Exists(destination),
                    "capture cleanup before release");
                outputHash=native.State.Sha256;
                logHash=log.Fingerprint!;
                native.Commit();
                Reject<InvalidDataException>(native.Commit,"single host release");
            }
            Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(destination)))==outputHash &&
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(journal)))==logHash,
                "disk bytes match both final values");
            using(var reopened=Session.Image(destination))
                Require(Contents(Select(reopened),"empty").SequenceEqual(data),"host copy can reopen");

            if(fold)return;
            string wrong=prefix+"-other.apfs";
            WriteSeed(wrong,seed);
            foreach(string mode in new[]{"path","identity","switched","reselected","ahead","log","stale"})
            {
                string target=prefix+"-"+mode+".apfs";
                using var source=Session.Image(input);
                var tree=Select(source);
                string id=source.WorkspaceIdentity();
                if(mode=="path")
                {
                    Reject<InvalidDataException>(()=>new ExistingVolume.Editor.Durable(wrong,target,owner:source),
                        "another file with identical bytes");
                    continue;
                }
                using var pin=WorkspaceFileGuard.Open(NativeVolumes.WorkspacePath(target),true);
                using var log=new WorkspaceLog(pin.Stream,mode=="identity"?new string('B',64):id,true);
                var live=new WorkspaceTree(tree,log,pin.AvailableBytes,imageAttributes:true);
                if(mode=="identity")
                {
                    Reject<InvalidDataException>(()=>new ExistingActiveImage(target,source,live,pin),"foreign journal");
                    continue;
                }
                using var native=new ExistingActiveImage(target,source,live,pin);
                int stops=0;
                var fs=new WorkspaceFileSystem(live,123,new(),_=>stops++,publish:native.Flush);
                if(mode=="switched")
                {
                    Select(source,3);
                    Require(fs.Flush(null!,null!,out _)==STATUS_IO_DEVICE_ERROR && stops==1 && !fs.Drain(),
                        "different selection invalidates active copy");
                }
                else if(mode=="ahead")
                {
                    native.Flush(true);
                    Reject<InvalidDataException>(native.Commit,"host did not drain");
                }
                else
                {
                    Require(fs.Drain() && native.State.Sha256==native.SourceSha256,"no-edit host drain");
                    if(mode=="reselected")
                    {
                        Select(source);
                        Reject<IOException>(native.Commit,"new catalog for the same selection");
                    }
                    if(mode=="log")
                    {
                        log.Dispose();
                        Reject<InvalidDataException>(native.Commit,"closed journal");
                    }
                    if(mode=="stale")
                    {
                        source.Dispose();
                        Reject<ObjectDisposedException>(native.Commit,"closed session");
                    }
                }
                Require(!File.Exists(target),"no publication on "+mode);
            }
            Require(File.ReadAllBytes(input).SequenceEqual(seed),"bound source preserved");
        }
    }
}

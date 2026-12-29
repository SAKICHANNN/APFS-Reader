using System.Reflection;
using System.Security.Cryptography;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class ClosingDispatcher(Action action):IDisposable
    {
        internal int Disposals;
        public void Dispose(){Disposals++;action();}
    }

    // Test only the actual stop / release path. No WinFsp dispatcher is
    // connected. The fake owner can issue the same late stop notification.
    public static void WorkspaceCloseTests(string root)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        static void Assign(object target,string name,object value)=>
            (target.GetType().GetField(name,flags)??throw new InvalidOperationException(name)).SetValue(target,value);
        string dir=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch",
            "late-release-"+Guid.NewGuid().ToString("N")))).FullName;
        string image=Path.GetFullPath(Path.Combine(root,"sample","DemoTimeline.apfs"));
        Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(image)))==
            "F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7","pinned synthetic timeline");
        int bad=0;
        foreach(string phase in new[]{"clean","source-on-stop","dispatcher-on-stop","source-on-sample","dispatcher-on-sample","counter-on-sample"})
        {
            using var session=Session.Image(image);
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"fixture allocations");
            string name=Path.Combine(dir,phase+".apfswork");
            using var pin=WorkspaceFileGuard.Open(name,true);
            using var log=new WorkspaceLog(pin.Stream,session.WorkspaceIdentity(),true);
            log.StartFingerprint();
            Action? duringSample=null;
            var tree=new WorkspaceTree(catalog,log,()=>{duringSample?.Invoke();return 1L<<30;});
            var node=tree.Create(@"\new.bin",false,WorkspaceTree.Normal);
            tree.Write(node,0,[0,1,2]);
            long generation=log.Generation;
            string expected=log.Fingerprint!;
            var mount=(WorkspaceMount)Activator.CreateInstance(typeof(WorkspaceMount),flags,null,[tree,'T'],null)!;
            void Loss()=>catalog.Invalidate(new IOException("synthetic source lost"));
            var dispatcher=new ClosingDispatcher(()=>
            {
                if(phase=="source-on-stop")Loss();
                if(phase=="dispatcher-on-stop")mount.Counters.Interrupted();
            });
            Assign(mount,"host",dispatcher);
            Require(mount.Counters.TryDrain(),"synthetic idle drain");
            var status=new DriveStatus
            {
                SessionId=Guid.NewGuid(),Letter='T',HostPid=123,VolumeSerialNumber=mount.Serial,StartedUtc=DateTimeOffset.UtcNow,
                SourceKind="image",SourceName=Path.GetFileName(image),VolumeName=catalog.Volume.Name,ReadOnly=false,
                ContainerId=view.Container.Uuid,VolumeId=catalog.Volume.Uuid,VolumeXid=catalog.Volume.Xid,
                Checkpoint=view.Selection.Checkpoint.Xid,Partition=1,WorkspaceName=Path.GetFileName(name)
            };
            var owner=new HostedDrive();
            Assign(owner,"workspace",mount);
            Assign(owner,"session",session);
            Assign(owner,"pin",pin);
            Assign(owner,"log",log);
            Assign(owner,"initial",status);
            Assign(owner,"drained",true);
            bool sampled=false;
            duringSample=()=>
            {
                sampled=true;
                if(phase=="source-on-sample")Loss();
                if(phase=="dispatcher-on-sample")mount.Counters.Interrupted();
                if(phase=="counter-on-sample")mount.Counters.Fail("synthetic I/O failure");
            };
            DriveStatus? delivered=null;
            try{delivered=owner.FinishDetachAsync(status,true).GetAwaiter().GetResult();}
            catch(IOException) when(phase!="clean"){}
            finally{owner.CloseAsync().GetAwaiter().GetResult();}
            bool ok=phase=="clean"?
                delivered!=null && delivered.WorkspaceSha256==expected && delivered.Errors==0 &&
                    delivered.WorkspaceGeneration==generation:delivered==null;
            if(!ok)bad++;
            Console.WriteLine($"{phase}  sampled={sampled} receipt={delivered?.WorkspaceSha256!=null} errors={mount.Counters.Errors} blocked={delivered==null}");
            Require(dispatcher.Disposals==1 && (!phase.EndsWith("-sample",StringComparison.Ordinal) || sampled) &&
                Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(name)))==expected,"preserved committed log "+phase);
        }
        Require(bad==0,"late faults cannot acknowledge a clean release "+bad);
        Console.WriteLine("PASS  final stop, sampling and callback faults never issue success");
    }
}

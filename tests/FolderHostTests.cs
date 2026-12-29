using Apfs.Core;
using Apfs.Mount;
using Location=Apfs.Reader.WorkspaceFileGuard.FolderLocation;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class RetryingFolderHost(Location lease):IDisposable
    {
        internal int Calls;
        public void Dispose()
        {
            lease.CheckParent();
            if(++Calls==1)throw new IOException("Synthetic stop failure");
        }
    }

    public static void FolderHostTests(string root)
    {
        string parent=Directory.CreateDirectory(Path.Combine(root,"scratch","folder-host-"+Guid.NewGuid().ToString("N"))).FullName;
        using var image=Fresh(4,[NewItem(16,2,"Samples"),NewItem(17,16,"Data.bin",0),
            NewItem(18,16,new string('x',200),0)],static (_,_,_)=>throw new InvalidOperationException());
        var tree=InspectFresh(image);
        var entries=tree.Root.Descendants().ToDictionary(e=>e.ObjectId);
        var file=entries[17];
        var longFile=entries[18];

        using var unattached=new Location(parent,Guid.NewGuid());
        using(var aborted=new DriveMount(tree,()=>unattached,false))
            Require(!aborted.IsMounted && aborted.UsesFolder,"reservation before host creation");
        Reject<ObjectDisposedException>(unattached.CheckParent,"startup failure releases the parent");

        using var previous=new Location(parent,Guid.NewGuid());
        using(var old=new DriveMount(tree,()=>previous,false,role:MountRole.EarlierLocal))
            Require(!old.IsMounted && old.UsesFolder && old.Role==MountRole.EarlierLocal,
                "an earlier local view keeps its own role in a folder");
        Reject<ObjectDisposedException>(previous.CheckParent,"earlier folder reservation released");

        using var lease=new Location(parent,Guid.NewGuid());
        var slow=new DeferredHost();
        using var view=new DriveMount(tree,()=>lease,true,slow);
        using var signal=new ManualResetEventSlim();
        view.Stopped+=signal.Set;
        Require(view.Ready && view.DriveLetter==null && view.UsesFolder && view.Role==MountRole.Single &&
            view.ResourceStreams && view.Root==lease.MountPoint+@"\","single folder with no drive letter");
        Reject<OperationCanceledException>(()=>view.VerifySelectionVolume(new(true)),"canceled volume check");
        Reject<InvalidOperationException>(()=>_=view.Letter,"no invented letter");
        Require(view.SelectionPath(file,false)==Path.Combine(view.Root,"Samples","Data.bin") &&
            view.SelectionPath(file,true)==view.SelectionPath(file,false),"data and shell point to the same file");
        Require(view.SelectionPath(longFile,true).Length>=260,"long folder prefix for extended data path");
        Reject<IOException>(()=>view.SelectionPath(longFile,false),"Explorer path length includes local folder");
        Reject<IOException>(()=>view.SelectionPath(entries[16],true),"folder is not a data stream");
        Reject<OperationCanceledException>(()=>view.PinSelection(file,new(true)),"canceled selection");
        Require(view.Ready && view.Counters.Errors==0,"these checks did not stop the host");

        // An ordinary directory appearing under a reserved name must
        // disarm the mount. Neither stopping nor retrying may remove it.
        Directory.CreateDirectory(lease.MountPoint);
        string keep=Path.Combine(lease.MountPoint,"keep");
        File.WriteAllBytes(keep,[17,33]);
        try
        {
            Reject<IOException>(()=>view.VerifySelectionVolume(),"lost folder identity");
            Require(slow.Entered.Task.Wait(5000) && !view.Ready && view.IsMounted &&
                !signal.IsSet && view.Counters.Errors==1,"the host is stopping");
            lease.CheckParent();
            Reject<ObjectDisposedException>(()=>view.VerifySelectionVolume(),"late selection volume check");
            Reject<ObjectDisposedException>(view.Check,"late verification rejected");
        }
        finally{slow.Release.TrySetResult();}
        Require(signal.Wait(5000),"stop notification");
        Reject<ObjectDisposedException>(lease.CheckParent,"pin released after stop");
        view.Dispose();
        Require(!view.IsMounted && slow.Calls==1 && !tree.Faulted,"host stopped once and source intact");

        using var other=new Location(parent,Guid.NewGuid());
        var retry=new RetryingFolderHost(other);
        using var second=new DriveMount(tree,()=>other,false,retry);
        Reject<IOException>(second.Dispose,"host teardown failed");
        Require(second.IsMounted && !second.Ready,"failed teardown is not a completed stop");
        other.RequireVacant();
        second.Dispose();
        second.Dispose();
        Reject<ObjectDisposedException>(other.CheckParent,"release after retry");
        Require(!second.IsMounted && retry.Calls==2 && Directory.EnumerateFileSystemEntries(parent).Count()==1 &&
            File.ReadAllBytes(keep).AsSpan().SequenceEqual(new byte[]{17,33}),"no path-based cleanup");

        using var fresh=new Location(parent,Guid.NewGuid());
        var completed=new DeferredHost();
        completed.Release.SetResult();
        using var single=new DriveMount(tree,()=>fresh,false,completed);
        using var standard=new DriveMount(tree,'r',MountRole.Single,false);
        Require(standard.DriveLetter=='R' && standard.Letter=='R' && !standard.UsesFolder &&
            standard.Root==@"R:\" && standard.SelectionPath(file,false)==@"R:\Samples\Data.bin",
            "letter path still uses the same normalized drive");
        Reject<ArgumentException>(()=>new Apfs.Reader.MountedVolumes(tree,single,standard,null),"pair with folder");
        Reject<ArgumentException>(()=>new Apfs.Reader.MountedVolumes(tree,standard,single,null),"folder as reference");
        using(var group=new Apfs.Reader.MountedVolumes(tree,single,null,null))
        {
            Require(group.Ready && group.UsesFolder && group.DriveLetter==null && group.Root==single.Root &&
                group.Letters==single.Root && group.Reference==null,"session sees a single folder");
        }
        Require(!single.Ready && !single.IsMounted && completed.Calls==1,"group stopped its own host");

        using var session=new Apfs.Reader.Session(Fresh(4,[],static (_,_,_)=>throw new InvalidOperationException()),
            "Example","Example");
        int attempts=0;
        IMountFolder Refuse(){attempts++;throw new IOException("Synthetic path conflict");}
        Reject<InvalidOperationException>(()=>session.AttachFolder(Refuse),"missing catalog");
        var inspect=session.Inspect(session.Layout.Single());
        Require(attempts==0,"reservation needs an active catalog");
        var active=session.Read(inspect.Selection.Volumes.Single());
        Reject<IOException>(()=>session.AttachFolder(Refuse),"unavailable destination");
        Require(attempts==1 && session.Mount==null && session.Catalog==active && !session.Failed,
            "no fallback mount or drive letter");
        session.CheckSpace();
        session.Dispose();
        Reject<ObjectDisposedException>(()=>session.AttachFolder(Refuse),"closed session");
        Require(attempts==1,"closed session never checked a name");
        Console.WriteLine("PASS  no-letter paths, reservation lifetime, interrupted identity and retry without path deletion");
    }
}

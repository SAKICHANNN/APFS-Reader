using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.ComponentModel;
using System.Security.Cryptography;
namespace Apfs.Tests;

internal static partial class Suite
{
    // A deliberately slow host. No device, volume, letter lookup, or WinFsp call.
    sealed class DeferredHost:IDisposable
    {
        internal readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Calls;
        public void Dispose()
        {
            Interlocked.Increment(ref Calls);
            Entered.TrySetResult();
            if(!Release.Task.Wait(10000))throw new TimeoutException("test host was not released");
        }
    }

    static void DriveStopChecks(string root)
    {
        var data=File.ReadAllBytes(Path.Combine(root,"sample","DemoTimeline.apfs"));
        Require(Convert.ToHexStringLower(SHA256.HashData(data))==TimelineLogical,"fixed timeline for in-memory stop checks");
        using var session=new Session(new BufferSource(data),"synthetic","synthetic");
        var view=session.Inspect(session.Layout.Single());
        session.Read(view.Selection.Volumes.Single());
        var pair=session.CompareVersions(16);
        var entry=pair.CurrentTree.Root.Descendants().First(e=>e.Readable);
        var prior=pair.ReferenceTree.Root.Descendants().First(e=>e.Readable);
        foreach(string reason in new[]{"serial","id","attributes","length","volume","interrupted","explicit"})
        {
            bool left=reason is "serial" or "attributes" or "volume";
            var a=new DeferredHost();
            var b=new DeferredHost();
            var held=left?a:b;
            var other=left?b:a;
            other.Release.SetResult();
            using var current=new DriveMount(pair.CurrentTree,'R',MountRole.Current,false,a);
            using var reference=new DriveMount(pair.ReferenceTree,'S',MountRole.Reference,false,b);
            using var group=new MountedVolumes(pair.CurrentTree,current,reference,pair);
            int signals=0;
            group.Stopped+=_=>Interlocked.Increment(ref signals);
            var target=left?current:reference;
            var file=left?entry:prior;
            var flags=FileAttributes.ReadOnly;
            Require(group.Ready && group.IsMounted && target.Ready,"fresh synthetic pair");
            try
            {
                target.ConfirmSelection(file,target.Serial,file.ObjectId,flags,(ulong)file.Length);
                if(reason=="explicit")_=Task.Run(target.Dispose);
                else if(reason=="interrupted")target.Counters.Interrupted();
                else if(reason=="volume")
                    Reject<Win32Exception>(()=>target.CheckLocked(()=>throw new Win32Exception(21)),"volume probe failure");
                else
                    Reject<IOException>(()=>target.ConfirmSelection(file,
                        reason=="serial"?target.Serial^1:target.Serial,reason=="id"?file.ObjectId^1:file.ObjectId,
                        reason=="attributes"?flags|FileAttributes.ReparsePoint:flags,
                        (ulong)file.Length+(reason=="length"?1UL:0UL)),"identity mismatch "+reason);
                if(reason!="explicit")Require(!group.Ready && !target.Ready,"request must block use before returning");
                Require(held.Entered.Task.Wait(5000),"deferred host received stop");
                Require(other.Entered.Task.Wait(5000),"sibling begins shutdown before the blocked host finishes");
                Require(target.IsMounted && group.IsMounted && !group.Ready && !target.Ready &&
                    Volatile.Read(ref signals)==0,"cannot reuse a letter during teardown");
                Require(target.Counters.Errors==(reason=="explicit"?0:1),"real failure recorded once "+reason);
                Reject<ObjectDisposedException>(()=>target.ConfirmSelection(file,target.Serial,file.ObjectId,flags,
                    (ulong)file.Length),"late identity check");
                Reject<IOException>(()=>group.Check(),"pair rejected before any native check");
            }
            finally{held.Release.TrySetResult();}
            Require(SpinWait.SpinUntil(()=>Volatile.Read(ref signals)==1,5000),"sibling release "+reason);
            group.Dispose();
            Require(!group.IsMounted && !group.Ready && a.Calls==1 && b.Calls==1 && signals==1 &&
                !session.Failed,"pair released once without invalidating APFS");
        }
        CheckDriveContention(pair.CurrentTree,entry);
        Console.WriteLine("PASS  in-memory volume and selection failures disarm both drives before host teardown");
    }

    static void CheckDriveContention(Catalog tree,Entry entry)
    {
        var host=new DeferredHost();
        host.Release.SetResult();
        using var drive=new DriveMount(tree,'R',MountRole.Single,false,host);
        using var group=new MountedVolumes(tree,drive,null,null);
        Reject<OperationCanceledException>(()=>drive.CheckLocked(()=>throw new OperationCanceledException()),"canceled check");
        Reject<OperationCanceledException>(()=>drive.PinSelection(entry,new(true)).Dispose(),"canceled selection");
        Reject<IOException>(()=>drive.PinSelection(tree.Root).Dispose(),"unsupported selection");
        using var entered=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        var busy=Task.Factory.StartNew(()=>drive.CheckLocked(()=>
        {
            entered.Set();
            if(!release.Wait(10000))throw new TimeoutException("test volume check held gate too long");
        }),CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        try
        {
            Require(entered.Wait(5000),"concurrent synthetic volume verification");
            Reject<IOException>(()=>drive.ConfirmSelectionReady(default),"selection must not wait on busy volume gate");
            Require(group.Ready && drive.Ready && drive.Counters.Errors==0 && host.Calls==0,
                "cancellation, unsupported names and contention are not evidence of lost identity");
        }
        finally{release.Set();}
        busy.GetAwaiter().GetResult();
        drive.ConfirmSelectionReady(default);
        group.Dispose();
        Require(!drive.IsMounted && !group.Ready && host.Calls==1 && drive.Counters.Errors==0,"normal explicit stop");
    }
}

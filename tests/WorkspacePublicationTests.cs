using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Images;
using System.Runtime.CompilerServices;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspacePublicationTests(string root)
    {
        MountRuntime.Prepare();
        WorkspaceCalls.Publication(root);
    }

    static partial class WorkspaceCalls
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Publication(string root)
        {
            int before=count;
            string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
            Require(DriverLabLocation.Allowed(project) && root=="artifacts" &&
                typeof(Suite).Assembly.Location.StartsWith(Path.Combine(project,"tests","bin")+
                    Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"private test assembly");
            using var pin=new InputPath(artifacts);
            string scratch=System.IO.Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
            using var scratchPin=new InputPath(scratch);

            var plan=new LabCycle(4,[new(2,"query",[3])]);
            using var source=new BufferSource(plan.Snapshot(LabCycleStage.Blank));
            var view=new Container(source).OpenBest();
            var catalog=view.Read(view.Volumes.Single());
            Require(view.CheckSpace(catalog).Consistent,"verified synthetic source");
            Lab CreateLab()
            {
                var lab=new Lab(catalog,Path.Combine(scratch,"query-"+Guid.NewGuid().ToString("N")+".apfswork"),
                    barrier:true,identity:plan.PreviousSha256,policy:new BlankVolumeAdmission(LabCycle.PayloadPages(4)));
                return lab;
            }
            static Task<T> Probe<T>(Func<T> read)=>Task.Factory.StartNew(read,CancellationToken.None,
                TaskCreationOptions.LongRunning,TaskScheduler.Default);
            using(var lab=CreateLab())
            {
                var h=lab.New(@"\saving");
                Require(lab.Put(h,[1,2,3])==0,"initial write");
                long generation=lab.Tree.Generation;
                using var entered=new ManualResetEventSlim();
                using var resume=new ManualResetEventSlim();
                int reentrant=0;
                lab.Barrier=final=>
                {
                    if(final)return;
                    reentrant=lab.Fs.GetVolumeInfo(out _);
                    entered.Set();
                    if(!resume.Wait(12000))throw new TimeoutException();
                };
                var saving=Task.Run(()=>lab.Fs.Flush(h.Node,h.Desc,out _));
                Task<bool>? volume=null;
                Task<int>? writer=null;
                bool timely=false;
                try
                {
                    Require(entered.Wait(4000) && !saving.IsCompleted &&
                        reentrant==STATUS_DEVICE_NOT_CONNECTED,"checkpoint consumer cannot call back into its own mount");
                    var quota=lab.Tree.AdmissionSpace!.Value;
                    volume=Probe(()=>lab.Fs.GetVolumeInfo(out var v)==0 &&
                        v.TotalSize==(ulong)quota.CapacityBytes && v.FreeSize==(ulong)quota.RemainingBytes);
                    timely=volume.Wait(1500);
                    Console.WriteLine($"QUERY  managed completedWhileHeld={timely}");
                    var rootLookup=Probe(()=>
                    {
                        byte[] byName=[],byHandle=[];
                        if(lab.Fs.GetSecurityByName(@"\",out uint attrs,ref byName)!=0 || byName.Length==0 ||
                            attrs!=WorkspaceTree.Directory)return false;
                        const uint readDirectory=0x00120089;
                        if(lab.Fs.Open(@"\",0x01000021,readDirectory,out var n,out var d,out var info,
                            out string normalized)!=0)return false;
                        try
                        {
                            return ReferenceEquals(n,lab.Tree.Root) && normalized==@"\" && info.IndexNumber==1 &&
                                info.FileAttributes==attrs && lab.Fs.GetSecurity(n,d,ref byHandle)==0 &&
                                byHandle.AsSpan().SequenceEqual(byName) && lab.Fs.GetFileInfo(n,d,out var current)==0 &&
                                current.IndexNumber==info.IndexNumber && current.FileAttributes==attrs;
                        }
                        finally{lab.Fs.Cleanup(n,d,@"\",0);lab.Fs.Close(n,d);}
                    });
                    Require(rootLookup.Wait(1500) && rootLookup.Result && !saving.IsCompleted &&
                        lab.Counters.Activity.OpenReadHandles==1 && lab.Tree.Generation==generation,
                        "read-only volume root lookup completes without taking a write handle");
                    bool sampled=false;
                    var state=Probe(()=>
                    {
                        try{lab.Fs.ReadState(()=>sampled=true,query:true);}
                        catch(WorkspacePublishingException)
                        {
                            try{lab.Fs.PendingWriteClosures(true);}
                            catch(WorkspacePublishingException){return true;}
                        }
                        return false;
                    });
                    Require(state.Wait(1500) && state.Result && !sampled && lab.Fs.Saving,
                        "query returns progress without an unverified status or log scan");
                    Volatile.Write(ref lab.Space,1L);
                    var low=Probe(()=>lab.Fs.GetVolumeInfo(out var v)==0 &&
                        v.TotalSize==(ulong)quota.CapacityBytes && v.FreeSize==0);
                    Require(low.Wait(1500) && low.Result,"ongoing checkpoint observes backing space loss");
                    Volatile.Write(ref lab.Space,1024L*1024*1024);
                    writer=Probe(()=>lab.Put(h,[9]));
                    Require(!writer.Wait(100) && !saving.IsCompleted && generation==lab.Tree.Generation,
                        "no early acknowledgement or writes during checkpoint");
                }
                finally{resume.Set();}
                Require(saving.Wait(4000) && saving.Result==0 && writer.Wait(4000) && writer.Result==0 &&
                    lab.Tree.Generation>generation && lab.Stops==0,"blocked write resumed after publication");
                Require(volume.Wait(4000) && timely && volume.Result,"volume space during checkpoint");
                bool visited=false;
                lab.Fs.ReadState(()=>visited=true,query:true);
                Require(visited && !lab.Fs.Saving,"latest status available after checkpoint");
                lab.Close(h);
                Require(lab.Fs.Drain() && lab.Fs.GetVolumeInfo(out _)==STATUS_DEVICE_NOT_CONNECTED,
                    "drain closes metadata access");
            }
            using(var lab=CreateLab())
            {
                var h=lab.New(@"\keep");
                using var started=new ManualResetEventSlim();
                using var resume=new ManualResetEventSlim();
                using var atGate=new CountdownEvent(6);
                lab.Barrier=_=>
                {
                    started.Set();
                    if(!resume.Wait(9000))throw new TimeoutException();
                };
                var saving=Probe(()=>lab.Fs.Flush(h.Node,h.Desc,out _));
                var attempts=new List<Task<bool>>();
                long generation=lab.Tree.Generation;
                try
                {
                    Require(started.Wait(4000),"non-probe requests barrier entered");
                    Task<bool> Attempt(string path,uint mode,uint rights,bool allowed)=>Probe(()=>
                    {
                        atGate.Signal();
                        int status=lab.Fs.Open(path,mode,rights,out var n,out var d,out _,out _);
                        if(status==0)lab.Close(new(n,d));
                        return (status==0)==allowed;
                    });
                    attempts.Add(Attempt(@"\",Directory,Attr,true));
                    attempts.Add(Attempt(@"\",Directory,Delete,true));
                    attempts.Add(Attempt(@"\",Directory|OnClose,R,false));
                    attempts.Add(Attempt(@"\",64,R,false));
                    attempts.Add(Attempt(@"\keep",0,R,true));
                    attempts.Add(Attempt(@"\missing",0,R,false));
                    Require(atGate.Wait(3000) && Task.WaitAny(attempts.ToArray(),150)<0 &&
                        !saving.IsCompleted && lab.Tree.Generation==generation && !lab.Tree.Root.DeletePending &&
                        lab.Counters.Activity.OpenReadHandles==1,"only exact root metadata probes can pass");
                }
                finally{resume.Set();}
                Require(Task.WaitAll(attempts.ToArray(),4000) && attempts.All(t=>t.Result) &&
                    saving.Wait(4000) && saving.Result==0 && generation==lab.Tree.Generation &&
                    lab.Counters.Activity.OpenReadHandles==1 && !lab.Tree.Root.DeletePending &&
                    lab.Stops==0,"ordinary access checks still apply afterwards");
                lab.Close(h);
                started.Reset();
                resume.Reset();
                var drain=Probe(()=>lab.Fs.Drain());
                try
                {
                    Require(started.Wait(4000),"drain held in final publication");
                    var observe=Probe(()=>
                    {
                        byte[] sd=[];
                        return lab.Fs.GetSecurityByName(@"\",out uint attrs,ref sd)==STATUS_DEVICE_NOT_CONNECTED &&
                            attrs==0 && sd.Length==0 &&
                            lab.Fs.Open(@"\",Directory,R,out var n,out var d,out _,out _)==STATUS_DEVICE_NOT_CONNECTED &&
                            n==null && d==null && lab.Fs.GetVolumeInfo(out var v)==STATUS_DEVICE_NOT_CONNECTED &&
                            v.TotalSize==0 && v.FreeSize==0;
                    });
                    Require(observe.Wait(2000) && observe.Result && !drain.IsCompleted &&
                        lab.Counters.Activity.OpenReadHandles==0,"no admission during final drain");
                }
                finally{resume.Set();}
                Require(drain.Wait(3000) && drain.Result && !lab.Fs.Saving && lab.Stops==0,"final quiescence");
            }
            // Hold the journal's own gate during a real VerifyCommitted scan.
            // A read fault must be visible even before the publisher unwinds.
            using(var lab=CreateLab())
            {
                var h=lab.New(@"\review");
                Require(lab.Put(h,[3,4])==0,"pre-scan content");
                using var entered=new ManualResetEventSlim();
                using var corrupt=new ManualResetEventSlim();
                using var failed=new ManualResetEventSlim();
                using var leave=new ManualResetEventSlim();
                lab.File.BeforeRead=()=>
                {
                    entered.Set();
                    if(!corrupt.Wait(8000))throw new TimeoutException();
                    lab.File.FailRead=true;
                };
                lab.Barrier=_=>
                {
                    try{lab.Log.VerifyCommitted();}
                    catch(IOException)
                    {
                        failed.Set();
                        if(!leave.Wait(6000))throw new TimeoutException();
                        throw;
                    }
                };
                var saving=Probe(()=>lab.Fs.Flush(h.Node,h.Desc,out _));
                try
                {
                    Require(entered.Wait(4000),"journal readback started");
                    var healthy=Probe(()=>lab.Fs.GetVolumeInfo(out var v)==0 && v.FreeSize>0);
                    Require(healthy.Wait(1500) && healthy.Result && !saving.IsCompleted,
                        "volume queries never serialize on the journal scanner");
                    corrupt.Set();
                    Require(failed.Wait(4000),"readback failure latched");
                    var denied=Probe(()=>lab.Fs.GetVolumeInfo(out var v)==STATUS_DEVICE_NOT_CONNECTED &&
                        v.TotalSize==0 && v.FreeSize==0);
                    Require(denied.Wait(1500) && denied.Result && !saving.IsCompleted,
                        "journal failure revokes in-flight observations");
                }
                finally{corrupt.Set();leave.Set();}
                Require(saving.Wait(4000) && saving.Result==STATUS_IO_DEVICE_ERROR && !lab.Fs.Saving &&
                    lab.Stops==1 && lab.Log.Faulted && !lab.Fs.Drain(),"failed scan cannot acknowledge a flush or drain");
                lab.Close(h);
            }
            // End a publication while its quota probe is still running.
            // The probe must fall back to the current view, never the old one.
            using(var lab=CreateLab())
            {
                var h=lab.New(@"\transition");
                using var entered=new ManualResetEventSlim();
                using var sampled=new ManualResetEventSlim();
                using var release=new ManualResetEventSlim();
                using var answer=new ManualResetEventSlim();
                lab.Barrier=_=>
                {
                    entered.Set();
                    if(!release.Wait(8000))throw new TimeoutException();
                };
                var saving=Probe(()=>lab.Fs.Flush(h.Node,h.Desc,out _));
                Task<ulong>? quota=null;
                long remaining=0;
                try
                {
                    Require(entered.Wait(4000),"transition barrier entered");
                    lab.SpaceProbe=()=>
                    {
                        lab.SpaceProbe=null;
                        sampled.Set();
                        if(!answer.Wait(8000))throw new TimeoutException();
                    };
                    quota=Probe(()=>lab.Fs.GetVolumeInfo(out var v)==0?v.FreeSize:ulong.MaxValue);
                    Require(sampled.Wait(3000),"quota read in progress");
                    release.Set();
                    Require(saving.Wait(3000) && saving.Result==0 && !quota.IsCompleted,"independent volume probe");
                    var prior=lab.Tree.AdmissionSpace!.Value;
                    Require(lab.Put(h,new byte[8193])==0,"later committed quota change");
                    remaining=lab.Tree.AdmissionSpace!.Value.RemainingBytes;
                    Require(remaining<prior.RemainingBytes,"actual capacity changed");
                }
                finally{release.Set();answer.Set();}
                Require(quota.Wait(3000) && quota.Result==(ulong)remaining,"old checkpoint discarded after transition");
                lab.Close(h);
            }
            using(var lab=CreateLab())
            {
                using var entered=new ManualResetEventSlim();
                using var release=new ManualResetEventSlim();
                lab.Barrier=_=>
                {
                    entered.Set();
                    if(!release.Wait(7000))throw new TimeoutException();
                };
                var saving=Probe(()=>lab.Fs.Flush(null!,null!,out _));
                try
                {
                    Require(entered.Wait(4000),"source loss barrier entered");
                    lab.SpaceProbe=()=>catalog.Invalidate(new IOException("synthetic publication source loss"));
                    var cut=Probe(()=>lab.Fs.GetVolumeInfo(out var v)==STATUS_DEVICE_NOT_CONNECTED &&
                        v.TotalSize==0 && v.FreeSize==0);
                    Require(cut.Wait(1500) && cut.Result && catalog.Faulted && !saving.IsCompleted,
                        "volume probe clears its answer on late source loss");
                }
                finally{release.Set();}
                Require(saving.Wait(4000) && saving.Result!=0 && !lab.Fs.Drain() &&
                    !lab.Fs.Saving,"source loss cannot be acknowledged");
            }
            Console.WriteLine($"PASS  {count-before} checkpoint query checks");
        }
    }
}

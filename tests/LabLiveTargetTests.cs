using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabLiveTargetTests(string root)
    {
        int start=count;
        Require(root=="artifacts" || root==Path.Combine(Environment.CurrentDirectory,"artifacts"),"local test root");
        CycleCases.LiveTargets();
        Console.WriteLine($"PASS  {count-start} exclusive live-target checks");
    }

    static partial class CycleCases
    {
        internal static void LiveTargets()
        {
            var origin=LabCycleOrigin.Fixture(4) with{Container=Guid.NewGuid(),Volume=Guid.NewGuid(),Label="实时卷 · COW"};
            var stages=Enum.GetValues<LabCycleStage>().Skip(1).ToArray();
            var folders=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rows=new LabCycleRevision[8][];
            rows[0]=[];
            for(int xid=2;xid<=8;xid++)rows[xid-1]=Sized(xid,xid==7?100:150);
            var second=LabCycle.Start(origin,rows[1]);
            var third=second.Next(rows[2]);
            var fourth=third.Next(rows[3]);

            LabLiveTarget Open()
            {
                var target=new LabLiveTarget(origin);
                Console.WriteLine("LIVE  "+Path.GetFileName(target.Folder));
                try
                {
                    Require(Path.GetDirectoryName(target.Folder)==Path.Combine(Environment.CurrentDirectory,"artifacts","scratch") &&
                        Path.GetFileName(target.Folder).StartsWith("fresh-apfs-",StringComparison.Ordinal) &&
                        Guid.TryParseExact(Path.GetFileName(target.Folder)["fresh-apfs-".Length..],"N",out _) &&
                        folders.Add(target.Folder),"unique private scratch child");
                    Require(target.Generation==1 && !target.Failed && target.CurrentSha256==second.PreviousSha256,
                        "canonical seed state");
                    return target;
                }
                catch{target.Dispose();throw;}
            }
            void Locked(LabLiveTarget target,int xid,string sha)
            {
                Require(target.Failed && target.Generation==xid && target.CurrentSha256==sha,"last verified endpoint only");
                Reject<InvalidOperationException>(()=>target.ReadVerified(),"no read after failure");
                Reject<InvalidOperationException>(()=>target.Publish(second),"no retry after failure");
            }
            using(var target=Open())
            {
                var initial=target.ReadVerified();
                Require(initial.AsSpan().SequenceEqual(second.Snapshot(LabCycleStage.Blank)),"actual blank bytes");
                initial[0]^=1;
                Require(Hash(target.ReadVerified())==second.PreviousSha256,"detached read");
                var plan=second;
                for(int xid=2;xid<=8;xid++)
                {
                    if(xid!=2)plan=plan.Next(rows[xid-1]);
                    var seen=new List<LabCycleStage>();
                    string after=target.Publish(plan,stage=>
                    {
                        Require(!target.Failed && target.Generation==xid-1 && target.CurrentSha256==plan.PreviousSha256,
                            "no early acknowledgement even at the last barrier");
                        seen.Add(stage);
                    });
                    Require(seen.SequenceEqual(stages) && after==plan.FinalSha256 && after==target.CurrentSha256 &&
                        target.Generation==xid && !target.Failed,"complete publication "+xid);
                    var bytes=target.ReadVerified();
                    Require(bytes.AsSpan().SequenceEqual(plan.Snapshot(LabCycleStage.Clean)) && Hash(bytes)==after,
                        "verified physical endpoint "+xid);
                    Observe(bytes,rows,xid);
                    if(xid==8)Require(CurrentRun(bytes).Start==91,"retired run actually reused");
                }
            }

            Require(fourth.Plan().All(batch=>batch.Pages.Count>0),"every fault follows actual writes");
            foreach(var stop in stages)
            {
                using var target=Open();
                target.Publish(second);
                target.Publish(third);
                var seen=new List<LabCycleStage>();
                Reject<OperationCanceledException>(()=>target.Publish(fourth,stage=>
                {
                    seen.Add(stage);
                    if(stage==stop)throw new OperationCanceledException();
                }),"interrupted before flush "+stop);
                Require(seen.SequenceEqual(stages.Take((int)stop)),"stopped without later writes "+stop);
                Locked(target,3,third.FinalSha256);
            }

            using(var target=Open())
            {
                target.Publish(second);
                var sibling=LabCycle.Start(origin,Sized(2,149)).Next(rows[2]);
                Require(sibling.Generation==3 && sibling.PreviousSha256!=target.CurrentSha256,"two different predecessors");
                Reject<InvalidDataException>(()=>target.Publish(sibling,_=>throw new Exception("unexpected write")),
                    "wrong predecessor with equal origin and XID");
                Locked(target,2,second.FinalSha256);
            }
            using(var target=Open())
            {
                Reject<InvalidDataException>(()=>target.Publish(LabCycle.Start(origin with{Volume=Guid.NewGuid()},rows[1])),
                    "foreign origin");
                Locked(target,1,second.PreviousSha256);
            }
            using(var target=Open())
            {
                target.Publish(second);
                Reject<InvalidDataException>(()=>target.Publish(second),"repeated generation");
                Locked(target,2,second.FinalSha256);
            }
            using(var target=Open())
            {
                Reject<InvalidOperationException>(()=>target.Publish(second,stage=>
                {
                    if(stage==LabCycleStage.Clean)
                        Reject<InvalidOperationException>(()=>target.Publish(second),"recursive publication");
                }),"cannot catch reentry and acknowledge");
                Locked(target,1,second.PreviousSha256);
            }
            using(var target=Open())
            using(var paused=new ManualResetEventSlim())
            using(var resume=new ManualResetEventSlim())
            {
                var writing=Task.Run(()=>target.Publish(second,stage=>
                {
                    if(stage!=LabCycleStage.Payload)return;
                    paused.Set();
                    if(!resume.Wait(30000))throw new TimeoutException();
                }));
                try
                {
                    Require(paused.Wait(30000) && !target.Failed && target.Generation==1 &&
                        target.CurrentSha256==second.PreviousSha256,"query last acknowledgement during pause");
                    Reject<InvalidOperationException>(()=>target.ReadVerified(),"concurrent uncommitted read");
                }
                finally{resume.Set();}
                Reject<InvalidOperationException>(()=>writing.GetAwaiter().GetResult(),"concurrent access invalidated publisher");
                Locked(target,1,second.PreviousSha256);
            }
            using(var target=Open())
            {
                Reject<InvalidOperationException>(()=>target.Publish(second,_=>target.Dispose()),"close during callback");
                Require(target.Failed && target.Generation==1,"close cannot publish");
                target.Dispose();
                Reject<ObjectDisposedException>(()=>target.ReadVerified(),"closed target");
            }
            var larger=origin with{MiB=16};
            using(var target=new LabLiveTarget(larger))
            {
                var plan=LabCycle.Start(larger,[]);
                Require(target.Publish(plan)==plan.FinalSha256 && target.Generation==2 &&
                    target.ReadVerified().LongLength==16L<<20,"16 MiB empty tree");
            }
            Reject<InvalidDataException>(()=>new LabLiveTarget(origin with{MiB=64}),"no arbitrary capacity");
        }
    }
}

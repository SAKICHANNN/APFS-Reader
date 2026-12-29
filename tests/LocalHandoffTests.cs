using Apfs.Reader;
using static Apfs.Reader.DriveController;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Feed the actual save protocol messages. The worker is simulated,
    // but the measured revision, file guards, journal and export are real.
    static DetachedWorkspace LocalHandoff(DriveStatus start,DriveStatus measured,SparseExport plan,
        string image,string workspace,string digest,string target)
    {
        Guid id=start.SessionId;
        var request=new Message(SavePrepare,id,Status:start);
        var ready=SaveOffer(request,measured) with{Text=LocalExportSize.Encode(plan)};
        var closed=measured with{WorkspaceSha256=digest};
        var done=SaveAnswer(measured,closed,new(image,workspace,""));
        Require(NativeImages.CanDetachAndSave(start) && plan.Length==16L<<20 && plan.Prefix==8L<<20,
            "fit larger than starter with smaller host allocation");
        Reject<ArgumentException>(()=>NativeImages.PrepareSaveAsync(start,target,4).GetAwaiter().GetResult(),
            "cannot force a local drive into its starter size");
        Reject<IOException>(()=>NativeImages.PrepareSaveAsync(start,image).GetAwaiter().GetResult(),
            "refuse occupied destination before any host lookup");
        foreach(string bad in new[]{"","4194304","local-fit-v1/016777216/8388608","local-fit-v1/16777216/0",
            "local-fit-v1/16777216/1","local-fit-v1/16777216/20971520","local-fit-v1/12582912/4194304",
            "local-fit-v1/16777216/8388608/extra","local-fit-v1/16777216/8388608 "})
        {
            using var invalid=new SaveScript(ready with{Text=bad});
            Reject<InvalidDataException>(()=>ExchangeSave(invalid,start,default,_=>throw new Exception(),
                _=>throw new Exception()).GetAwaiter().GetResult(),"invalid fit dimensions");
            Require(invalid.ReadCommands().SequenceEqual(new[]{request}),"no commit after invalid dimensions");
        }

        using(var missing=new SaveScript(ready with{Text=null}))
        {
            Reject<IOException>(()=>ExchangeSave(missing,start,default,_=>throw new Exception(),
                _=>throw new Exception()).GetAwaiter().GetResult(),"old handoff cannot skip preflight");
            Require(missing.ReadCommands().SequenceEqual(new[]{request}),"no fallback to an ordinary disconnect");
        }
        using(var failed=new SaveScript(ready))
        {
            int probes=0;
            Reject<IOException>(()=>ExchangeSave(failed,start,default,_=>throw new Exception(),size=>
            {
                probes++;
                Require(size.Prefix==plan.Prefix,"preflight uses planned data region");
                throw new IOException("No space left.");
            }).GetAwaiter().GetResult(),"no space");
            Require(probes==1 && failed.ReadCommands().SequenceEqual(new[]{request}),"no commit without space");
        }
        using(var stop=new CancellationTokenSource())
        using(var canceled=new SaveScript(ready))
        {
            Reject<OperationCanceledException>(()=>ExchangeSave(canceled,start,stop.Token,_=>throw new Exception(),
                _=>stop.Cancel()).GetAwaiter().GetResult(),"cancel after measuring");
            Require(canceled.ReadCommands().SequenceEqual(new[]{request}),"no commit after canceled preflight");
        }
        var late=closed with{WorkspaceGeneration=closed.WorkspaceGeneration+1,WorkspaceBytes=closed.WorkspaceBytes+8192};
        Reject<IOException>(()=>SaveReceipt(measured,late,image,workspace),"changed revision cannot inherit an estimate");
        using(var raced=new SaveScript(ready,done with{Status=late}))
            Reject<IOException>(()=>ExchangeSave(raced,start,default,_=>Task.FromResult(0),_=>{})
                .GetAwaiter().GetResult(),"inconsistent final revision rejected by receiver");
        using var script=new SaveScript(ready,done);
        int phase=0;
        var receipt=ExchangeSave(script,start,default,_=>
        {
            Require(phase==1,"preflight before host exit");
            phase++;
            return Task.FromResult(0);
        },size=>
        {
            Require(phase==0 && size==new LocalExportSize(plan.Length,plan.Prefix),"same fitted layout");
            WorkspaceFileGuard.PreviewImage(target,size.Prefix);
            phase++;
        }).GetAwaiter().GetResult();
        Require(phase==2 && receipt==new DetachedWorkspace(closed,image,workspace) && !File.Exists(target) &&
            script.ReadCommands().SequenceEqual(new Message[]{request,new(SaveCommit,id),new("ack",id)}),
            "preflight, explicit commit, exact receipt and host exit before writing");
        return receipt;
    }
}

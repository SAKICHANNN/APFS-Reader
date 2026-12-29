using Apfs.Core;
using Apfs.Export;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void TransferProgressChecks(string target,CopyPlan plan)
    {
        var single=new CopyPlan(plan.Catalog,[plan.Catalog.Find("欢迎使用.txt")!]);
        var seen=new List<CopyProgress>();
        var observer=new CopyObserver(seen.Add);
        var first=VerifiedCopy.Run(single,target,observer);
        Require(first is {Complete:true,VerifiedFiles:1} &&
            seen.First() is {Stage:CopyStage.Copying,DataPhase:true,Verified:0,VerifiedBytes:0} &&
            seen.Any(p=>p.Stage==CopyStage.Verified && p.VerifiedBytes==first.VerifiedBytes) &&
            seen.Last() is {Stage:CopyStage.Finalizing,Verified:1,DataPhase:false} &&
            seen.All(p=>p.VerifiedBytes<=single.Bytes && p.Failed+p.Verified+p.Skipped==p.Done &&
                p.CheckedBytes>=p.VerifiedBytes*3 && p.Fraction is >=0 and <=1),"progress separates data and finalization");
        seen.Clear();
        var tail=Supplement.Review(plan,first.Folder);
        var rest=VerifiedCopy.Run(tail,target,observer);
        Require(rest.Complete && rest.VerifiedBytes+first.VerifiedBytes==plan.Bytes &&
            seen.First() is {Stage:CopyStage.CheckPreviousBefore,ReviewIndex:1,ReviewCount:1,VerifiedBytes:0} &&
            seen[^2] is {Stage:CopyStage.CheckPreviousAfter,ReviewIndex:1,ReviewCount:1} &&
            seen.Last().VerifiedBytes==rest.VerifiedBytes && seen[^2].VerifiedBytes==rest.VerifiedBytes &&
            seen.Select(p=>p.VerifiedBytes).SequenceEqual(seen.Select(p=>p.VerifiedBytes).Order()) &&
            seen.All(p=>p.TotalBytes==tail.Bytes && p.Total==tail.TotalItems),"prior review bytes do not enlarge the denominator");
        using var cancel=new CancellationTokenSource();
        var late=VerifiedCopy.Run(single,target,new CopyObserver(p=>
        {
            if(p.Stage==CopyStage.Finalizing)cancel.Cancel();
        }),cancel.Token);
        Require(late is {Complete:false,Verified:1,Cancelled:true,Stable:false} &&
            ArchiveAudit.Run(late.Folder,late.ManifestSha256) is {OriginalComplete:false,Matches:true},
            "cancel after every payload finished is still an interrupted batch");
        Console.WriteLine("PASS  transfer stages, verified bytes, independent rechecks and interrupted finalization");
    }
}

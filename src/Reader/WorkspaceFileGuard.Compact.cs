using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Reader;

internal sealed partial class WorkspaceFileGuard
{
    sealed class CompactProgress(IProgress<ScanProgress> sink,Action room):IProgress<ScanProgress>
    {
        public void Report(ScanProgress value)
        {
            sink.Report(value);
            room();
        }
    }

    // No caller receives a general-purpose rename operation. The exclusive
    // stage stays in the pinned destination folder through the final checks.
    internal static WorkspaceMaintenanceResult PublishCompact(string path,WorkspaceMaintenanceResult plan,
        Catalog tree,WorkspaceLog source,Action confirmSource,CancellationToken cancel,IProgress<ScanProgress> progress)
    {
        cancel.ThrowIfCancellationRequested();
        using var output=StageRecovery(path,plan.PackedBytes);
        void Room()=>Session.CheckWorkspaceRoom(output.AvailableBytes(),plan.PackedBytes-output.Stream.Length);
        Room();
        using var target=new WorkspaceLog(output.Stream,plan.SourceId,true,cancel);
        target.StartFingerprint(cancel);
        var copy=WorkspaceRepack.Copy(tree,source,target,cancel,new CompactProgress(progress,Room));
        if(copy.Generation!=plan.Generation || copy.SourceBytes!=plan.SourceBytes ||
            copy.Blocks!=plan.Blocks || copy.PayloadBytes!=plan.PayloadBytes || copy.RecoveredTailBytes!=0 ||
            copy.TargetBytes!=plan.PackedBytes || target.Generation!=1 || target.FileBytes!=copy.TargetBytes ||
            target.Fingerprint is not {} digest)
            throw new InvalidDataException("压实结果与源工作区的清单核算不符。");
        progress.Report(new("复核压实副本与原始工作区",copy.TargetBytes,copy.TargetBytes));
        confirmSource();
        // Compare an independent replay and complete readback against the
        // hash built as the target was written. Publish only this handle.
        target.VerifyCommitted(cancel,digest);
        Room();
        var completed=plan with{TargetBytes=copy.TargetBytes,TargetGeneration=target.Generation,TargetSha256=digest};
        output.RenameStage(cancel);
        return completed;
    }
}

using Apfs.Core;

namespace Apfs.Reader.Transactions;

internal sealed partial class ReopenSource
{
    /// <summary>
    /// Publish the next transaction to a NEW .apfs file. The input must be a
    /// fully replayable single-chunk native image with an independently trusted
    /// receipt. Both images retain their UUIDs. Keep edit bodies stable until
    /// the first progress report. Only a successful rename yields a receipt.
    /// </summary>
    internal static ReopenReceipt PublishContinuation(string image,ReopenReceipt expected,string destination,
        ReadOnlySpan<ContinuationEdit> edits,ulong modified,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        RequireContinuationProfile(expected);
        WorkspaceFileGuard.CheckImagePath(image);
        WorkspaceFileGuard.CheckImagePath(destination);
        if(image.Equals(destination,StringComparison.OrdinalIgnoreCase))
            throw new IOException("续写必须使用新的镜像文件名。");

        // Own the read-only lease, including through the final rename. No
        // callback can retire it or modify the private transaction and plan.
        using var source=Open(image,expected,cancel);
        WorkspaceFileGuard.PreviewImage(destination,expected.Bytes);
        var next=source.PrepareContinuation(cancel).Replace(edits,modified,cancel);
        var ordered=ActiveImage.OrderedBatches(next);
        var result=expected with{Xid=next.Generation,Sha256=next.FinalSha256};
        cancel.ThrowIfCancellationRequested();

        var buffer=new byte[1<<20];
        using var stage=FreshImageFile.CreateRevisable(destination,expected.Bytes);
        try
        {
            // Copy actual input bytes. The independently reconstructed seed
            // is a comparator, never a substitute for the pinned input.
            while(stage.Written<expected.Bytes)
            {
                cancel.ThrowIfCancellationRequested();
                source.file.Read(stage.Written,buffer);
                stage.Append(buffer);
                progress?.Report(new("复制只读原件",stage.Written,expected.Bytes));
            }
            using(var prior=stage.Seal(cancel))
            {
                Need(stage.Sha256==next.PreviousSha256,"staged predecessor digest");
                next.CheckContinuationStage(prior,false,cancel);
            }
            progress?.Report(new("核对原件并写入新检查点",0,2));
            source.Verify(cancel);
            using(var revised=stage.Revise(next.PreviousSha256,next.FinalSha256,ordered,cancel))
            {
                progress?.Report(new("复核新检查点和只读原件",1,2));
                // No callbacks after this point. Check the exact revised
                // bytes and every checkpoint before the last source check.
                Need(stage.Sha256==next.FinalSha256,"staged successor digest");
                next.CheckContinuationStage(revised,true,cancel);
            }
            source.Verify(cancel);
            Need(source.file.SameFile,"source identity changed during final verification");
            stage.Commit(cancel);
            return result;
        }
        catch(OperationCanceledException e) when(cancel.IsCancellationRequested)
        {
            throw new OperationCanceledException($"已取消，未发布新镜像。请勿使用临时文件 {stage.PartialPath}。",e,cancel);
        }
        catch(Exception e)
        {
            throw new IOException($"新镜像未发布。请勿使用临时文件 {stage.PartialPath}。{e.Message}",e);
        }
        finally{Array.Clear(buffer);}
    }
}

internal sealed partial class VolumeTransaction
{
    // Compare through the stage's read-only view, without exposing either
    // private array or allocating another full-size snapshot.
    internal void CheckContinuationStage(ISource stage,bool revised,CancellationToken cancel)
    {
        var exact=revised?work:seed;
        Need(Generation is >=3 and <=LastReplayableXid+1 && policy==Policy.Volume &&
            exact.Length>0 && stage.Length==exact.Length,
            "wrong continuation");
        ActiveImage.CheckRevision(stage,Origin,revised?Generation:Generation-1,revised?FinalSha256:PreviousSha256,
            cancel,exact);
    }
}

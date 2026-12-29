using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

internal sealed partial class ActiveImage
{
    readonly ReopenSource? continuation;
    readonly string? inputKey;

    // Invoked only during the final, drained receipt check. The owner does
    // not send the result unless the non-replacing rename also succeeds.
    internal override string? HistoryForPublication()
    {
        lock(gate)
        {
            Need(!failed && !closed && drained && !published);
            if(state.Xid is <=VolumeTransaction.LastReplayableXid or int.MaxValue)return null;
            if(writer.Current is not {} plan || plan.Generation!=state.Xid ||
                plan.FinalSha256!=state.Sha256 || plan.ExpectedSize!=current.Length)
                throw new InvalidDataException("无法核对接续凭据的来源。");
            // An idle high-generation copy has no new publication history.
            // Only the separately retained original can authenticate it.
            var key=state.Generation==0?inputKey:plan.HistoryKey();
            Need(VolumeTransaction.MatchesHistoryKey(key,state.Xid,current.Length,state.Sha256));
            return key;
        }
    }

    // The host retains both the source lease and the authenticated workspace
    // session. Revisions are applied only to an exclusive NEW file. An idle
    // drain preserves every byte, including the original checkpoint number.
    internal ActiveImage(string path,Session session,WorkspaceTree tree,WorkspaceFileGuard guard,
        ReopenSource.Continuation predecessor,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(predecessor);
        continuation=predecessor.Lease;
        inputKey=predecessor.InputHistoryKey;
        this.tree=tree;
        origin=predecessor.Origin;
        Name=Path.GetFileName(path);
        tree.BindContinuation(new ContinuationAdmission(VolumeTransaction.PayloadPages(origin.MiB),tree));
        writer=new(origin,session,tree,guard,cancel:cancel,continuation:predecessor);
        Need(writer.Current==predecessor.Predecessor && writer.Generation==0 && tree.Generation==0);
        file=FreshImageFile.CreateRevisable(path,predecessor.Bytes);
        try
        {
            predecessor.CopyInto(file,cancel);
            current=file.Seal(cancel);
            state=new(predecessor.Predecessor.Generation,0,predecessor.Sha256);
            Check(state,cancel);
            predecessor.Predecessor.CheckContinuationBytes(current,cancel);
            predecessor.Verify(cancel);
        }
        catch
        {
            current?.Dispose();
            file.Dispose();
            throw;
        }
    }
}

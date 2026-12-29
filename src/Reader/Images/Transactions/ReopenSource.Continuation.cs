namespace Apfs.Reader.Transactions;

internal sealed record ContinuationEdit(ulong Id,byte[] Data);

internal sealed partial class ReopenSource
{
    static void RequireContinuationProfile(ReopenReceipt proof)
    {
        ArgumentNullException.ThrowIfNull(proof);
        Need(proof.Bytes is (4L<<20) or (16L<<20) or (64L<<20) or (128L<<20),
            "续写仅支持本程序生成的 4、16、64 或 128 MiB 单块组镜像。");
        Need(proof.Xid is >=2 and <=VolumeTransaction.LastReplayableXid,
            $"仅凭整卷摘要续写支持 XID 2 至 {VolumeTransaction.LastReplayableXid}。更高版本还需上次发布时另存的接续凭据。");
    }

    /// <summary>
    /// Replay a canonical single-chunk predecessor from its original blank.
    /// Only a read-only lease authenticated by Open supplies input. The
    /// allocator uses the reconstructed chain, never the source free lists.
    /// There is no writable handle, device path or publication step here.
    /// </summary>
    internal Continuation PrepareContinuation(CancellationToken cancel=default)=>Continuation.Open(this,cancel);

    // This path never substitutes a caller-supplied key for full replay at
    // low XIDs. The caller must independently trust BOTH publication records.
    internal Continuation PrepareAnchoredContinuation(string trustedKey,CancellationToken cancel=default)=>
        Continuation.OpenAnchored(this,trustedKey,cancel);

    internal sealed partial class Continuation
    {
        readonly ReopenSource source;
        readonly VolumeTransaction previous;
        readonly VolumeRevision[] originals;
        internal VolumeOrigin Origin=>previous.Origin;
        internal ulong Modified=>previous.Modified;
        internal ulong NextObjectId=>previous.NextObjectId;
        internal string Sha256=>previous.FinalSha256;
        internal long Bytes=>previous.ExpectedSize;

        Continuation(ReopenSource source,VolumeTransaction previous,VolumeRevision[] originals)
        {
            this.source=source;
            this.previous=previous;
            this.originals=originals;
        }

        internal static Continuation Open(ReopenSource source,CancellationToken cancel)=>
            OpenCore(source,null,cancel);

        internal static Continuation OpenAnchored(ReopenSource source,string trustedKey,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            Need(trustedKey!=null,"请提供上次成功卸载时另存的接续凭据。");
            return OpenCore(source,trustedKey,cancel);
        }

        static Continuation OpenCore(ReopenSource source,string? trustedKey,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(source.disposed,source);
            var proof=source.proof;
            Need(proof.Disk==null,"整盘镜像仅支持另存为独立新版本。");
            if(trustedKey==null)RequireContinuationProfile(proof);
            else Need(VolumeTransaction.MatchesHistoryKey(trustedKey,proof.Xid,proof.Bytes,proof.Sha256),
                "接续凭据与镜像版本、大小或独立摘要不符。仅高代镜像可使用该凭据。");
            source.Verify(cancel);
            int mib=checked((int)(proof.Bytes>>20));
            ulong created=source.Catalog.Root.Inode!.Created.Word;
            var origin=mib>16?VolumeOrigin.ForLarge(mib,proof.ContainerId,proof.VolumeId,proof.Label,created):
                VolumeOrigin.Checked(new(mib,proof.ContainerId,proof.VolumeId,proof.Label,created));

            var rows=new VolumeRevision[source.entries.Length];
            int remaining=VolumeTransaction.PayloadPages(mib)-rows.Length;
            for(int i=0;i<rows.Length;i++)
            {
                cancel.ThrowIfCancellationRequested();
                var e=source.entries[i];
                Need(e.Length>=0 && e.Length<=(long)remaining*Block,"predecessor quota");
                remaining-=Pages(e.Length);
                byte[]? data=null;
                if(e.Read is {} read)
                {
                    data=new byte[checked((int)e.Length)];
                    for(int at=0;at<data.Length;at+=65536)
                    {
                        cancel.ThrowIfCancellationRequested();
                        var part=data.AsSpan(at,Math.Min(65536,data.Length-at));
                        Need(read(at,part)==part.Length,"short predecessor read");
                    }
                }
                rows[i]=new(e.Id,e.Parent,e.Name,data,e.Created,e.Modified,e.Changed,e.Accessed);
            }

            cancel.ThrowIfCancellationRequested();
            var prior=trustedKey==null?source.ReplayPredecessor(origin,rows,cancel):
                source.AnchoredPredecessor(origin,rows,trustedKey,cancel);
            Need(prior.Generation==proof.Xid && prior.ExpectedSize==proof.Bytes,"wrong reconstruction geometry");
            // Low XIDs compare to a full replay. High XIDs compare to the
            // independently authenticated immutable copy after verification.
            prior.CheckContinuationBytes(source.file,cancel);
            Need(prior.FinalSha256.Equals(proof.Sha256,StringComparison.OrdinalIgnoreCase),
                "reconstructed predecessor digest");
            source.Verify(cancel);
            return new(source,prior,rows){InputHistoryKey=trustedKey};
        }

        static int Pages(long length)=>checked((int)((length+Block-1)/Block));

        internal VolumeTransaction Replace(ulong id,byte[] data,ulong modified,CancellationToken cancel=default)=>
            Replace([new(id,data)],modified,cancel);

        /// <summary>
        /// Each call derives an independent successor from the same immutable predecessor.
        /// Supply stable bodies for existing regular files only. The explicit
        /// Unix nanoseconds must be representable in Windows ticks and apply to
        /// mtime, ctime and this transaction. Keep the original lease open.
        /// Any publisher must reverify that lease and the staged APFS contents.
        /// </summary>
        internal VolumeTransaction Replace(ReadOnlySpan<ContinuationEdit> edits,ulong modified,
            CancellationToken cancel=default)
        {
            cancel.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(source.disposed,source);
            source.Healthy();
            Need(modified>=Modified && modified<=long.MaxValue-2 && modified%100==0,"invalid replacement time");
            Need(!edits.IsEmpty && edits.Length<=originals.Length,"invalid replacement count");
            var changes=new Dictionary<ulong,byte[]>();
            foreach(var edit in edits)
                Need(edit is {Data:not null} && changes.TryAdd(edit.Id,edit.Data),"missing or repeated replacement");

            // Charge the *final* namespace, including unchanged files and
            // partial last pages. Bound all body copies by the fixed slot.
            int remaining=VolumeTransaction.PayloadPages(Origin.MiB)-originals.Length;
            var rows=(VolumeRevision[])originals.Clone();
            for(int i=0;i<rows.Length;i++)
            {
                cancel.ThrowIfCancellationRequested();
                var row=rows[i];
                changes.Remove(row.Id,out var data);
                remaining-=Pages((data??row.Data)?.LongLength??0);
                Need(remaining>=0,"replacement exceeds the slot");
                if(data==null)continue;
                Need(row.Data!=null,"cannot replace a directory");
                rows[i]=row with{Data=data.ToArray(),Modified=modified,Changed=modified};
            }
            Need(changes.Count==0,"unknown replacement ID");
            cancel.ThrowIfCancellationRequested();
            var next=previous.Next(rows,modified);
            Need(next.Generation==checked(previous.Generation+1) && next.Origin==Origin && next.ExpectedSize==Bytes &&
                next.NextObjectId==NextObjectId && next.PreviousSha256==Sha256,"wrong continuation lineage");
            WorkspaceProjection.Verify(next,rows,cancel);
            ObjectDisposedException.ThrowIf(source.disposed,source);
            source.Healthy();
            cancel.ThrowIfCancellationRequested();
            return next;
        }
    }
}

internal sealed partial class VolumeTransaction
{
    // XID 2 occupies slot zero. Its first reuse is XID 2 + VolumeSlots,
    // when a complete replay from this single file is no longer guaranteed.
    internal const int LastReplayableXid=1+VolumeSlots;

    // Compare directly against the private baseline without another snapshot.
    internal void CheckContinuationBytes(Apfs.Core.ISource source,CancellationToken cancel)
    {
        Need((anchorOnly || Generation is >=2 and <=LastReplayableXid) && policy==Policy.Volume &&
            source.Length==work.Length,"wrong predecessor");
        var buffer=new byte[1<<20];
        for(int at=0;at<work.Length;at+=buffer.Length)
        {
            cancel.ThrowIfCancellationRequested();
            source.Read(at,buffer);
            Need(work.AsSpan(at,buffer.Length).SequenceEqual(buffer),anchorOnly?
                "镜像与已核验的接续底本不一致，无法续写。":"镜像与逐代重建的完整内容不一致，无法续写。");
        }
        cancel.ThrowIfCancellationRequested();
    }
}

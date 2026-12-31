using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Editor
    {
        // Regenerate each native checkpoint without using the stored change
        // pages. The journal is always bound to the first image, even when
        // the current checkpoint has allocated new file identifiers.
        internal static ExistingVolume ReplayRecorded(ExistingVolume source,WorkspaceLog log,
            ReadOnlySpan<RecordedStep> receipts,CancellationToken cancel=default)
            =>ProjectRecorded(source,log,receipts,null,cancel).Recorded;

        static (ExistingVolume Recorded,ExistingVolume? Candidate) ProjectRecorded(ExistingVolume source,
            WorkspaceLog log,ReadOnlySpan<RecordedStep> receipts,string? newer,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            Need(source.image.Detached && source.Length==4L<<20 && log.IsReadOnlyOriginal &&
                log.RecoveredTailBytes==0 && receipts.Length is >0 and <=128 &&
                log.FileBytes<=(1L<<30)/receipts.Length,"unbounded or writable recorded workspace");
            var steps=receipts.ToArray();
            var origin=new SourceBinding(source,cancel);
            Need(log.SourceIdentity==origin.Identity,"recorded journal identity");
            long generation=0,length=0;
            ulong xid=source.Checkpoint.Xid;
            string previous=origin.Sha256;
            foreach(var step in steps)
            {
                Need(step is {Transfer.Pages:>0} && step.Generation>generation && step.JournalBytes>length &&
                    step.Xid==xid+1 && step.OpeningSha256==previous &&
                    step.Transfer.ImageSha256!=previous,"incomplete recorded receipts");
                xid=step!.Xid;
                generation=step.Generation;
                length=step.JournalBytes;
                previous=step.Transfer.ImageSha256;
            }
            if(newer==null)
                Need(generation==log.Generation && length==log.FileBytes,"journal extends beyond the last receipt");
            else
                Need(generation<log.Generation && length<log.FileBytes,"no later committed journal");
            string seal=newer??steps[^1].JournalSha256;
            log.StartFingerprint(cancel);
            Need(log.Fingerprint==seal,"recorded workspace digest");
            log.VerifyCommitted(cancel,seal);

            // Keep the previous prefix alive through the next projection.
            // A workspace data map may still refer to the preceding window.
            WorkspaceLog? retained=null;
            Editor? prior=null;
            try
            {
                foreach(var step in steps)
                {
                    cancel.ThrowIfCancellationRequested();
                    WorkspaceLog? window=step.Generation==log.Generation?null:log.Earlier(step.Generation,cancel);
                    try
                    {
                        var view=window??log;
                        view.StartFingerprint(cancel);
                        Need(view.Generation==step.Generation && view.FileBytes==step.JournalBytes &&
                            view.Fingerprint==step.JournalSha256 && view.RecoveredTailBytes==0,
                            "recorded prefix does not match its receipt");
                        var receipt=new WorkspaceReceipt(origin.Identity,step.Generation,step.JournalBytes,step.JournalSha256);
                        var next=Continue(view,receipt);
                        next.Apply(true,cancel,null,record:(pending,updated,work)=>
                        {
                            Need(pending!=null && updated.Checkpoint.Xid==step.Xid && updated.image.Detached &&
                                pending.Transfers().Length==step.Transfer.Pages,"missing recorded projection");
                            var generated=pending!.Capture(work);
                            try
                            {
                                Need(generated.Sha256==step.Transfer.RecordSha256 &&
                                    updated.DigestWithCancellation(work)==step.Transfer.ImageSha256,
                                    "workspace projection disagrees with recorded changes");
                            }
                            finally{Array.Clear(generated.Bytes);}
                        });
                        Need(next.generation==step.Generation && next.seal==step.JournalSha256 &&
                            next.current.Checkpoint.Xid==step.Xid,"wrong reconstructed generation");
                        retained?.Dispose();
                        retained=window;
                        window=null;
                        prior=next;
                    }
                    finally{window?.Dispose();}
                }
                var recorded=prior!.current;
                ExistingVolume? candidate=null;
                if(newer!=null)
                {
                    // The journal may have reached its commit seal before
                    // the next native intent. Keep that projection separate.
                    var receipt=new WorkspaceReceipt(origin.Identity,log.Generation,log.FileBytes,newer);
                    var next=Continue(log,receipt);
                    next.Apply(true,cancel,null);
                    Need(next.generation==log.Generation && next.seal==newer && next.current.image.Detached &&
                        (ReferenceEquals(next.current,recorded) || next.Xid==recorded.Checkpoint.Xid+1),
                        "unexpected later journal projection");
                    candidate=next.current;
                }
                log.VerifyCommitted(cancel,seal);
                cancel.ThrowIfCancellationRequested();
                return (recorded,candidate);
            }
            finally{retained?.Dispose();}

            Editor Continue(WorkspaceLog view,WorkspaceReceipt receipt)
            {
                var tree=new WorkspaceTree(source.View,view,static ()=>0,cancel,imageAttributes:true);
                var next=new Editor(source,tree,receipt,cancel);
                if(prior!=null)
                {
                    next.current=prior.current;
                    next.accepted=prior.accepted;
                    next.generation=prior.generation;
                    next.seal=prior.seal;
                }
                return next;
            }
        }
    }
}

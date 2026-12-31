using Apfs.Mount;
using Stage=Apfs.Reader.FreshImageFile.ExistingStage;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Editor
    {
        void Persist(Stage stage,Revision.Publication? publication,ExistingVolume updated,bool final,
            long revision,string digest,CancellationToken cancel)
        {
            if(publication!=null)stage.Advance(publication,cancel);
            else if(!final)stage.Inspect(updated,cancel);
            if(final)stage.Finish(updated,cancel);
            Stable(revision,digest,cancel);
        }

        void Stable(long revision,string digest,CancellationToken cancel)
        {
            log.VerifyCommitted(cancel,digest);
            Need(!live.Failed && !live.Catalog.Faulted && revision==log.Generation &&
                digest==log.Fingerprint,"workspace changed during APFS flush");
            cancel.ThrowIfCancellationRequested();
        }

        // Own both image handles. The caller keeps the exclusive journal
        // open until after dispatcher shutdown and the final release check.
        internal sealed class Durable:IDisposable
        {
            readonly object gate=new();
            readonly Stage stage;
            enum Phase { Opening,Active,Busy,Drained,Published,Failed,Closed }
            Phase phase;
            Editor? editor;
            FileStream? journal;
            Admission? admission;
            Stage.Journal? final;
            internal SourceBinding Binding=>stage.Binding;
            internal string PartialPath=>stage.PartialPath;
            internal long Transferred=>stage.Transferred;
            internal int JournalPages{get{lock(gate)return editor?.Current.JournalPages??0;}}
            internal NativeDiskLayout? Disk=>stage.Disk;
            internal string? FinalDigest{get{lock(gate)return final?.Output.Partition;}}
            internal string? FinalDiskDigest{get{lock(gate)return final?.Output.Disk;}}
            internal ulong Xid{get{lock(gate)return editor?.Xid??Binding.Source.Checkpoint.Xid;}}
            internal long Generation{get{lock(gate)return editor?.Generation??0;}}

            internal Durable(string image,string destination,CancellationToken cancel=default,Session? owner=null,
                NativeVolumes.PreparationMeter? meter=null,FreshImageFile.CopySource? prepared=null)
                =>stage=new(image,destination,cancel,owner,meter,prepared);

            void Run(Phase required,Phase next,Action work)
            {
                lock(gate)
                {
                    try
                    {
                        Need(phase==required,"inactive existing-volume session");
                        phase=Phase.Busy;
                        work();
                        Need(phase==Phase.Busy,"interrupted existing-volume session");
                        phase=next;
                    }
                    catch
                    {
                        if(phase!=Phase.Closed)phase=Phase.Failed;
                        stage.Abort();
                        throw;
                    }
                }
            }

            internal void Attach(WorkspaceTree tree,FileStream stream,CancellationToken cancel=default)
                =>Run(Phase.Opening,Phase.Active,()=>
                {
                    var log=tree.CommittedLog;
                    Need(tree.ImageAttributes && log.Owns(stream) && stream.CanRead && stream.CanWrite &&
                        stream.CanSeek && log.FileBytes==stream.Length,"unbound live journal");
                    editor=new(Binding.Source,tree,null,cancel,Binding);
                    journal=stream;
                    admission=new(editor);
                    tree.BindExisting(admission);
                });

            internal void Flush(bool closing)=>Flush(closing,default);

            internal void Flush(bool closing,CancellationToken cancel)
                =>Run(Phase.Active,closing?Phase.Drained:Phase.Active,()=>
                {
                    var active=editor!;
                    active.Apply(closing,cancel,stage);
                    if(!closing)
                    {
                        admission!.Refresh();
                        return;
                    }
                    var receipt=WorkspaceReceipt.Capture(active.log,journal!,Binding.Identity,active.seal,cancel);
                    Need(receipt.Generation==active.Generation && !active.live.Failed &&
                        !active.live.Catalog.Faulted,"unconfirmed final workspace");
                    final=new(active.live,journal!,receipt,stage.Drained(active.current,cancel));
                });

            internal ImageResult Commit(CancellationToken cancel=default)
            {
                ImageResult? result=null;
                Run(Phase.Drained,Phase.Published,()=>
                {
                    var check=final??throw new InvalidDataException("Missing final journal check.");
                    result=stage.Commit(editor!.Current,cancel,check);
                });
                return result!;
            }

            public void Dispose()
            {
                lock(gate)
                {
                    if(phase==Phase.Closed)return;
                    phase=Phase.Closed;
                    stage.Dispose();
                }
            }
        }
    }
}

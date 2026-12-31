using Apfs.Mount;
using System.Security.Cryptography;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Editor
    {
        // These callbacks belong to an exclusive lab owner. It keeps the
        // original, all records and all receipts through the final drain.
        internal interface IRecordedMedia
        {
            long Length{get;}
            int Read(PublicationStage stage,long at,Span<byte> bytes);
            int Write(PublicationStage stage,long at,ReadOnlySpan<byte> bytes);
            void Flush(PublicationStage stage);
            (Publication.IChangeStore Record,Publication.IChangeStore Pin,Publication.IChangeStore Intent) Begin(ulong xid);
            // The owner must retain this anchor independently or throw.
            void Anchor(ulong xid,string digest);
        }

        internal sealed record RecordedStep(ulong Xid,long Generation,long JournalBytes,string JournalSha256,
            string OpeningSha256,Publication.TransferReceipt Transfer);

        // Only an in-memory detached base inside the small transfer bound.
        // There is no path or physical write handle in this adapter.
        internal sealed class Recorded
        {
            readonly Editor editor;
            readonly Admission admission;
            readonly IRecordedMedia media;
            sealed record Saved(RecordedIntent Plan,Publication.IChangeStore Record,
                Publication.IChangeStore Pin,Publication.IChangeStore Intent);
            readonly List<Saved> history=[];
            int phase=1;
            long recordBytes;
            string image;
            internal ulong Xid=>editor.Xid;
            internal long Generation=>editor.Generation;

            internal Recorded(ExistingVolume source,WorkspaceTree tree,FileStream file,IRecordedMedia media,
                CancellationToken cancel=default)
            {
                cancel.ThrowIfCancellationRequested();
                this.media=media;
                var log=tree.CommittedLog;
                Need(source.image.Detached && source.Length==4L<<20 && tree.ImageAttributes &&
                    log.Owns(file) && file.CanRead && file.CanWrite && file.CanSeek && file.Length==log.FileBytes,
                    "detached small image and matching journal required");
                var origin=new SourceBinding(source,cancel);
                image=origin.Sha256;
                editor=new(source,tree,null,cancel,origin);
                Inspect(source,cancel);
                admission=new(editor,()=>RecordedBounds.Fits(history.Count+1,source.Length,
                    log.FileBytes,recordBytes,1));
                tree.BindExisting(admission);
                phase=0;
            }

            // Receipts are released only after a successful terminal flush.
            internal RecordedStep[] Receipts()
            {
                Need(Volatile.Read(ref phase)==2,"recorded session not drained");
                return history.Select(item=>item.Plan.Expected).ToArray();
            }

            void Ready()
            {
                Need(Volatile.Read(ref phase)==1 && media.Length==editor.original.Length &&
                    Volatile.Read(ref phase)==1,"inactive recorded session or changed size");
            }

            int Read(PublicationStage stage,long at,Span<byte> bytes)
            {
                Ready();
                int n=media.Read(stage,at,bytes);
                Ready();
                return n;
            }

            int Write(PublicationStage stage,long at,ReadOnlySpan<byte> bytes)
            {
                Ready();
                int n=media.Write(stage,at,bytes);
                Ready();
                return n;
            }

            void Sync(PublicationStage stage)
            {
                Ready();
                media.Flush(stage);
                Ready();
            }

            void Inspect(ExistingVolume expected,CancellationToken cancel)
            {
                Ready();
                _=new Publication.Target(expected,expected.Length,static (_,_,_)=>throw new InvalidOperationException(),
                    static _=>throw new InvalidOperationException(),Read,cancel);
            }

            void Check(int index,CancellationToken cancel)
            {
                Ready();
                cancel.ThrowIfCancellationRequested();
                var (plan,record,pin,intent)=history[index];
                plan.Verify(intent);
                var receipt=plan.Expected.Transfer;
                int size=checked(B+receipt.Pages*(8+2*B));
                string digest=receipt.RecordSha256;
                Need(size<=Publication.MaxRecordBytes && record.Length==size && pin.Length==32,"missing change history");
                Span<byte> hash=stackalloc byte[32];
                var expected=Convert.FromHexString(digest);
                ChunkVerify.PrepareReadback(expected,hash);
                Need(pin.Read(0,hash)==32 && hash.SequenceEqual(expected),"changed transfer digest");
                using var computed=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer=new byte[64<<10];
                try
                {
                    for(int at=0;at<size;at+=buffer.Length)
                    {
                        Ready();
                        cancel.ThrowIfCancellationRequested();
                        var part=buffer.AsSpan(0,Math.Min(size-at,buffer.Length));
                        part.Fill((byte)(1+at/buffer.Length));
                        Need(record.Read(at,part)==part.Length,"incomplete saved transaction");
                        computed.AppendData(part);
                    }
                    Need(record.Length==size && pin.Length==32 && computed.GetHashAndReset().AsSpan().SequenceEqual(expected),
                        "altered recorded transaction");
                    ChunkVerify.PrepareReadback(expected,hash);
                    Need(pin.Read(0,hash)==32 && hash.SequenceEqual(expected) && pin.Length==32,
                        "changed digest during history read");
                    plan.Verify(intent);
                    Ready();
                }
                finally{Array.Clear(buffer);}
            }

            void Persist(Publication? pending,ExistingVolume updated,CancellationToken cancel)
            {
                Ready();
                if(pending==null)
                {
                    Inspect(updated,cancel);
                    return;
                }
                Need(ReferenceEquals(pending.Previous,editor.current) && ReferenceEquals(pending.Verified,updated) &&
                    updated.Checkpoint.Xid==editor.current.Checkpoint.Xid+1,"stale recorded change");
                var log=editor.log;
                string digest=log.Fingerprint??throw new InvalidDataException("Missing workspace fingerprint.");
                long revision=log.Generation,bytes=log.FileBytes;
                int pages=pending.Transfers().Length;
                Need(RecordedBounds.Fits(history.Count+1,updated.Length,bytes,recordBytes,pages),
                    "recorded change would exceed verification bounds");
                ulong xid=updated.Checkpoint.Xid;
                var (record,pin,intent)=media.Begin(xid);
                Ready();
                Need(intent!=null && !ReferenceEquals(record,intent) && !ReferenceEquals(pin,intent) &&
                    intent.Length==0,"fresh intent store required");
                bool Reused(Publication.IChangeStore store)=>ReferenceEquals(store,record) ||
                    ReferenceEquals(store,pin) || ReferenceEquals(store,intent);
                foreach(var item in history)
                    Need(!Reused(item.Record) && !Reused(item.Pin) && !Reused(item.Intent),"reused history store");
                if(history.Count>0)Check(history.Count-1,cancel);
                RecordedIntent? plan=null;
                void CheckReady(){cancel.ThrowIfCancellationRequested();Ready();}
                void Prepare(Publication.Preparation step)
                {
                    CheckReady();
                    Need(step.Opening==image,"changed opening image");
                    var expected=new RecordedStep(xid,revision,bytes,digest,image,
                        new(step.RecordSha256,step.Proposed,step.Pages));
                    plan=new(expected,history.Count==0?null:history[^1].Plan.Sha256);
                    plan.Persist(intent!,CheckReady);
                    media.Anchor(xid,plan.Sha256);
                    CheckReady();
                    plan.Verify(intent!);
                    if(history.Count>0)Check(history.Count-1,cancel);
                    editor.Stable(revision,digest,cancel);
                }
                void Bound()
                {
                    CheckReady();
                    Need(plan!=null,"missing prepared intent");
                    plan!.Verify(intent!);
                    CheckReady();
                }
                int Put(PublicationStage stage,long at,ReadOnlySpan<byte> data)
                {
                    Bound();
                    return Write(stage,at,data);
                }
                void Barrier(PublicationStage stage)
                {
                    Sync(stage);
                    Bound();
                }
                var receipt=new Publication.RecordedTarget(pending).Apply(updated.Length,Put,Barrier,Read,
                    record,pin,cancel,Prepare);
                CheckReady();
                Need(plan?.Expected.Transfer==receipt,"transfer differs from prepared intent");
                plan!.Verify(intent!);
                history.Add(new(plan,record,pin,intent!));
                recordBytes+=RecordedBounds.RecordBytes(receipt.Pages);
                image=receipt.ImageSha256;
            }

            internal void Flush(bool final)=>Flush(final,default);
            internal void Flush(bool final,CancellationToken cancel)
            {
                try
                {
                    Need(Interlocked.CompareExchange(ref phase,1,0)==0,"busy or stopped recorded session");
                    cancel.ThrowIfCancellationRequested();
                    if(history.Count>0)Check(history.Count-1,cancel);
                    editor.Apply(final,cancel,null,record:Persist);
                    if(final)
                    {
                        for(int i=0;i<history.Count;i++)Check(i,cancel);
                        Inspect(editor.current,cancel);
                    }
                    else admission.Refresh();
                    editor.Stable(editor.generation,editor.seal,cancel);
                    Ready();
                    Need(Interlocked.CompareExchange(ref phase,final?2:0,1)==1,"interrupted recorded session");
                }
                catch{Interlocked.Exchange(ref phase,-1);throw;}
            }
        }
    }
}

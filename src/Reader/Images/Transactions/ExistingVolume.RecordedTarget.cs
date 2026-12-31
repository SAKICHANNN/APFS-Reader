using Apfs.Core;
using System.Security.Cryptography;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        internal sealed partial class Publication
        {
            // Separate, private append-once storage supplied by the lab. A
            // successful Flush must include the backing storage, not just
            // managed buffers. Read starts at the specified byte offset.
            internal interface IChangeStore
            {
                long Length{get;}
                int Append(ReadOnlySpan<byte> bytes);
                void Flush();
                int Read(long offset,Span<byte> bytes);
            }

            internal sealed record Preparation(string Opening,string Proposed,string RecordSha256,int Pages);
            internal sealed record TransferReceipt(string RecordSha256,string ImageSha256,int Pages);

            // The one-shot path requires an immutable original in memory.
            // It has no file or device opener and cannot borrow the target
            // as its own reference. A failure leaves both records intact.
            internal sealed class RecordedTarget(Publication operation)
            {
                int state;

                void Ready(CancellationToken cancel)
                {
                    cancel.ThrowIfCancellationRequested();
                    Need(Volatile.Read(ref state)==1,"retired recorded target");
                }

                internal TransferReceipt Apply(long length,ChunkWrite write,Action<PublicationStage> flush,
                    ChunkRead read,IChangeStore record,IChangeStore receipt,CancellationToken cancel=default,
                    Action<Preparation>? prepare=null)
                {
                    try
                    {
                        Need(Interlocked.CompareExchange(ref state,1,0)==0,"busy or retired recorded target");
                        var token=operation.plan.cancel;
                        using var both=token.CanBeCanceled && cancel.CanBeCanceled && token!=cancel
                            ?CancellationTokenSource.CreateLinkedTokenSource(token,cancel):null;
                        var work=both?.Token??(cancel.CanBeCanceled?cancel:token);
                        var saved=Transfer(length,write,flush,read,record,receipt,work,prepare);
                        Ready(work);
                        Need(Interlocked.CompareExchange(ref state,2,1)==1,"interrupted recorded target");
                        return saved;
                    }
                    catch{Interlocked.Exchange(ref state,-1);throw;}
                }

                TransferReceipt Transfer(long length,ChunkWrite write,Action<PublicationStage> flush,
                    ChunkRead read,IChangeStore record,IChangeStore receipt,CancellationToken cancel,
                    Action<Preparation>? prepare)
                {
                    Ready(cancel);
                    ArgumentNullException.ThrowIfNull(write);
                    ArgumentNullException.ThrowIfNull(flush);
                    ArgumentNullException.ThrowIfNull(read);
                    ArgumentNullException.ThrowIfNull(record);
                    ArgumentNullException.ThrowIfNull(receipt);
                    var source=operation.Previous;
                    Need(source.image.Detached && operation.Verified.image.Detached && source.Length==length &&
                        length<=128L<<20 && !ReferenceEquals(record,receipt) && record.Length==0 && receipt.Length==0,
                        "detached image and two empty stores required");

                    var saved=operation.Capture(cancel);
                    byte[] pin=Convert.FromHexString(saved.Sha256);
                    var buffer=new byte[64<<10];
                    int index=0;
                    PublicationStage active=PublicationStage.Blank;
                    try
                    {
                        // Check the target before even creating a record. The
                        // ordinary transfer engine rechecks it before mutation.
                        var target=new Target(source,length,Write,Sync,Read,cancel);
                        Store(record,saved.Bytes);
                        Check(record,saved.Bytes);
                        Store(receipt,pin);
                        CheckBoth();
                        var validated=Recover(operation.Snapshot(PublicationStage.Blank),saved.Bytes,saved.Sha256,cancel);
                        Need(validated.AtOriginal && !validated.AtRevised,"invalid recovery endpoints");
                        if(prepare!=null)
                        {
                            Ready(cancel);
                            prepare(new(Convert.ToHexString(saved.Bytes.AsSpan(56,32)),
                                Convert.ToHexString(saved.Bytes.AsSpan(88,32)),saved.Sha256,operation.plan.writes.Count));
                            CheckBoth();
                        }
                        target.Advance(operation,cancel);
                        target.Finish(operation.Verified,cancel);
                        Need(index==operation.plan.writes.Count,"incomplete recorded transfer");
                        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        long offset=0;
                        target.VerifyFinished(operation.Verified,cancel,(at,bytes)=>
                        {
                            Need(at==offset,"recorded digest order");
                            digest.AppendData(bytes);
                            offset+=bytes.Length;
                        });
                        byte[] hash=digest.GetHashAndReset();
                        Need(offset==length && hash.AsSpan().SequenceEqual(saved.Bytes.AsSpan(88,32)),
                            "recorded final image changed");
                        CheckBoth();
                        return new(saved.Sha256,Convert.ToHexString(hash),index);
                    }
                    finally
                    {
                        Array.Clear(buffer);
                        Array.Clear(saved.Bytes);
                    }

                    void Store(IChangeStore store,ReadOnlySpan<byte> bytes)
                    {
                        Ready(cancel);
                        Need(store.Length==0,"change storage no longer empty");
                        Ready(cancel);
                        if(store.Append(bytes)!=bytes.Length)throw new IOException("Short change record append.");
                        Ready(cancel);
                        store.Flush();
                        Ready(cancel);
                    }

                    void Check(IChangeStore store,ReadOnlySpan<byte> expected)
                    {
                        Ready(cancel);
                        Need(store.Length==expected.Length,"change storage length changed");
                        for(int at=0;at<expected.Length;at+=buffer.Length)
                        {
                            Ready(cancel);
                            var part=expected.Slice(at,Math.Min(buffer.Length,expected.Length-at));
                            var actual=buffer.AsSpan(0,part.Length);
                            ChunkVerify.PrepareReadback(part,actual);
                            if(store.Read(at,actual)!=actual.Length)throw new EndOfStreamException("Short change record.");
                            Ready(cancel);
                            Need(actual.SequenceEqual(part),"change record readback");
                        }
                        Need(store.Length==expected.Length,"unexpected change record tail");
                        Ready(cancel);
                    }

                    void CheckBoth()
                    {
                        Check(record,saved.Bytes);
                        Check(receipt,pin);
                    }

                    int Read(PublicationStage stage,long at,Span<byte> bytes)
                    {
                        Ready(cancel);
                        int count=read(stage,at,bytes);
                        Ready(cancel);
                        return count;
                    }

                    int Write(PublicationStage stage,long at,ReadOnlySpan<byte> bytes)
                    {
                        Ready(cancel);
                        if(stage!=active)
                        {
                            CheckBoth();
                            active=stage;
                        }
                        // A coalesced payload transfer must match every
                        // individual page in the persisted transaction.
                        for(int i=0;i<bytes.Length;i+=B)
                        {
                            Need(index<operation.plan.writes.Count,"extra recorded transfer");
                            int pos=B+index*TransferBytes;
                            ReadOnlySpan<byte> row=saved.Bytes.AsSpan(pos,TransferBytes);
                            Need(row.U32(0)==(uint)stage && (long)row.U32(4)*B==at+i &&
                                bytes.Slice(i,B).SequenceEqual(row[(8+B)..]),"unrecorded transfer");
                            index++;
                        }
                        Ready(cancel);
                        int count=write(stage,at,bytes);
                        Ready(cancel);
                        return count;
                    }

                    void Sync(PublicationStage stage)
                    {
                        Ready(cancel);
                        flush(stage);
                        Ready(cancel);
                        CheckBoth();
                    }
                }
            }
        }
    }
}

using Apfs.Core;
using System.Security.Cryptography;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        internal sealed partial class Publication
        {
            // A bounded experiment for one complete, validated transaction.
            // The checksum must be retained separately from the record.
            // No path, writable handle or public recovery command is involved.
            internal sealed record ChangeRecord(byte[] Bytes,string Sha256);
            internal sealed record Recovery(ExistingVolume Original,ExistingVolume Revised,
                PublicationStage LastCompatibleStage,bool AtOriginal,bool AtRevised);

            const int RecordLimit=4096;
            const int TransferBytes=8+2*B;
            internal const int MaxRecordBytes=B+RecordLimit*TransferBytes;
            static ReadOnlySpan<byte> Magic=>"APFSRW01"u8;

            internal ChangeRecord Capture(CancellationToken cancel=default)
            {
                using var both=cancel.CanBeCanceled && plan.cancel.CanBeCanceled && cancel!=plan.cancel
                    ?CancellationTokenSource.CreateLinkedTokenSource(plan.cancel,cancel):null;
                var work=both?.Token??(cancel.CanBeCanceled?cancel:plan.cancel);
                work.ThrowIfCancellationRequested();
                var source=plan.source;
                Need(source.Length<=128L<<20 && plan.writes.Count is >0 and <=RecordLimit,
                    "change record bounds");
                var data=new byte[B+plan.writes.Count*TransferBytes];
                Magic.CopyTo(data);
                W64(data,8,(ulong)source.Length);
                W64(data,16,source.Checkpoint.Xid);
                source.ContainerId.TryWriteBytes(data.AsSpan(24,16));
                source.Volume.Uuid.TryWriteBytes(data.AsSpan(40,16));
                Convert.FromHexString(source.DigestWithCancellation(work)).CopyTo(data,56);
                Convert.FromHexString(Verified.DigestWithCancellation(work)).CopyTo(data,88);
                W32(data,120,(uint)plan.writes.Count);
                W32(data,124,B);

                using var pages=new JournalWindow();
                int pos=B;
                foreach(var (stage,block,slot) in plan.writes)
                {
                    work.ThrowIfCancellationRequested();
                    W32(data,pos,(uint)stage);
                    W32(data,pos+4,(uint)block);
                    // A retired slot can be used again in the same plan.
                    // Both entries retain the original, pre-retirement bytes.
                    source.Page(block).CopyTo(data.AsSpan(pos+8,B));
                    pages.Read(slot).CopyTo(data.AsSpan(pos+8+B,B));
                    pos+=TransferBytes;
                }
                string digest=Convert.ToHexString(SHA256.HashData(data));
                work.ThrowIfCancellationRequested();
                return new(data,digest);
            }

            // Recovery builds two detached views of the observed bytes. It
            // cannot restore over the observation, even on a clean match.
            internal static Recovery Recover(ReadOnlySpan<byte> observed,ReadOnlySpan<byte> record,
                string expected,CancellationToken cancel=default)
            {
                cancel.ThrowIfCancellationRequested();
                Need(record.Length is >=B and <=MaxRecordBytes && expected is {Length:64},
                    "incomplete change record");
                ReadOnlySpan<byte> data=record.ToArray();
                Need(expected==Convert.ToHexString(SHA256.HashData(data)) && data[..8].SequenceEqual(Magic) &&
                    data.U64(8)==(ulong)observed.Length && data.U32(124)==B &&
                    !data[128..B].ContainsAnyExcept((byte)0),"change record binding");
                uint count=data.U32(120);
                Need(count is >0 and <=RecordLimit && data.Length==B+count*TransferBytes,
                    "change record size");
                var image=Detach(observed,cancel);
                var original=new List<(PublicationStage Stage,int At,Slot Page)>();
                var writes=new List<(PublicationStage Stage,int At,Slot Page)>();
                var first=new Dictionary<int,byte[]>();
                var retired=new HashSet<int>();
                var staged=new HashSet<int>();
                var previous=PublicationStage.Retired;
                for(int pos=B;pos<data.Length;pos+=TransferBytes)
                {
                    cancel.ThrowIfCancellationRequested();
                    uint step=data.U32(pos),address=data.U32(pos+4);
                    Need(step>=(uint)previous && step<=(uint)PublicationStage.Clean &&
                        address<image.Length/B,"change record stage or address");
                    var stage=(PublicationStage)step;
                    int block=(int)address;
                    Need((stage==PublicationStage.Clean)==(block==0) &&
                        (stage==PublicationStage.Clean)==(pos==data.Length-TransferBytes),
                        "primary must be last");
                    var before=data.Slice(pos+8,B);
                    var after=data.Slice(pos+8+B,B);
                    if(stage==PublicationStage.Retired)
                        Need(retired.Add(block) && !after.ContainsAnyExcept((byte)0),"invalid retirement");
                    else Need(staged.Add(block),"duplicate native transfer");
                    if(first.TryGetValue(block,out var old))
                        Need(retired.Contains(block) && before.SequenceEqual(old),"changed original page");
                    else
                    {
                        var bytes=before.ToArray();
                        first.Add(block,bytes);
                        original.Add((stage,block,new(bytes,null,0)));
                    }
                    writes.Add((stage,block,new(after.ToArray(),null,0)));
                    previous=stage;
                }
                var oldPages=image.Apply(original,PublicationStage.Clean);
                var newPages=image.Apply(writes,PublicationStage.Clean);
                string start=Convert.ToHexString(data.Slice(56,32)),end=Convert.ToHexString(data.Slice(88,32));
                Need(start!=end && oldPages.Hash(cancel)==start && newPages.Hash(cancel)==end,
                    "bytes outside change set or damaged page images");

                var source=new ExistingVolume(oldPages,false,cancel);
                var result=new ExistingVolume(newPages,false,cancel);
                Need(source.ContainerId==new Guid(data.Slice(24,16)) && source.Volume.Uuid==new Guid(data.Slice(40,16)) &&
                    source.Checkpoint.Xid==data.U64(16) && result.ContainerId==source.ContainerId &&
                    result.Volume.Uuid==source.Volume.Uuid && result.Volume.Id==source.Volume.Id &&
                    result.Checkpoint.Xid==source.Checkpoint.Xid+1 && result.PreviousXid==source.Checkpoint.Xid &&
                    retired.SetEquals(source.retired),"change record identity or history");
                foreach(var (stage,at,_) in writes)
                {
                    cancel.ThrowIfCancellationRequested();
                    Need(!Protected(source,at) && (source.prior==null || !Protected(source.prior,at)),
                        "protected native transfer");
                    if(stage is PublicationStage.Payload or PublicationStage.Objects)
                        Need(source.Available(at) && result.allocation.Live(at),"unallocated change");
                    else Need(!source.allocation.Ordinary(at),"unexpected metadata location");
                }

                var last=FindBarrier(source,writes,image,cancel);
                string actual=image.Hash(cancel);
                cancel.ThrowIfCancellationRequested();
                return new(source,result,last,actual==start,actual==end);
            }
        }
    }
}

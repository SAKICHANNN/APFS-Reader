using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Editor
    {
        // A prepared change is a prediction. Only comparison against the
        // observed bytes can establish how much of the transfer took place.
        internal sealed class RecordedIntent
        {
            internal const int Size=256;
            readonly byte[] bytes;
            internal string Sha256{get;}
            internal RecordedStep Expected{get;}
            readonly string? previous;

            static bool Valid(string? text)=>text is {Length:64} && text.All(char.IsAsciiHexDigitUpper) &&
                text.Any(c=>c!='0');

            internal RecordedIntent(RecordedStep step,string? prior)
            {
                var change=step.Transfer;
                Need(step.Xid>=2 && step.Generation>0 && step.JournalBytes>=3*B && step.JournalBytes%B==0 &&
                    change.Pages is >0 and <=4096 && step.OpeningSha256!=change.ImageSha256 &&
                    Valid(step.OpeningSha256) && Valid(change.ImageSha256) && Valid(step.JournalSha256) &&
                    Valid(change.RecordSha256) && (prior==null || Valid(prior)),"invalid recorded intent");
                Expected=step;
                previous=prior;
                bytes=new byte[Size];
                "APFSINT1"u8.CopyTo(bytes);
                WriteUInt64LittleEndian(bytes.AsSpan(8),step.Xid);
                WriteInt64LittleEndian(bytes.AsSpan(16),step.Generation);
                WriteInt64LittleEndian(bytes.AsSpan(24),step.JournalBytes);
                WriteInt32LittleEndian(bytes.AsSpan(32),change.Pages);
                WriteInt32LittleEndian(bytes.AsSpan(36),B);
                Convert.FromHexString(step.OpeningSha256).CopyTo(bytes,40);
                Convert.FromHexString(change.ImageSha256).CopyTo(bytes,72);
                Convert.FromHexString(step.JournalSha256).CopyTo(bytes,104);
                Convert.FromHexString(change.RecordSha256).CopyTo(bytes,136);
                if(prior!=null)Convert.FromHexString(prior).CopyTo(bytes,168);
                Sha256=Convert.ToHexString(SHA256.HashData(bytes));
            }

            internal void Persist(Publication.IChangeStore file,Action ready)
            {
                ready();
                Need(file.Length==0,"intent store in use");
                ready();
                if(file.Append(bytes)!=Size)throw new IOException("Short intent append.");
                ready();
                file.Flush();
                ready();
                Verify(file);
                ready();
            }

            internal void Verify(Publication.IChangeStore file)
            {
                Span<byte> actual=stackalloc byte[Size];
                ChunkVerify.PrepareReadback(bytes,actual);
                Need(file.Length==Size && file.Read(0,actual)==Size && actual.SequenceEqual(bytes) &&
                    file.Length==Size,"intent changed");
            }

            static RecordedIntent Parse(ReadOnlySpan<byte> data,string anchor)
            {
                Need(data.Length==Size && Valid(anchor),"recorded intent length or anchor");
                var receipt=new Publication.TransferReceipt(Convert.ToHexString(data[136..168]),
                    Convert.ToHexString(data[72..104]),ReadInt32LittleEndian(data[32..]));
                var step=new RecordedStep(ReadUInt64LittleEndian(data[8..]),ReadInt64LittleEndian(data[16..]),
                    ReadInt64LittleEndian(data[24..]),Convert.ToHexString(data[104..136]),
                    Convert.ToHexString(data[40..72]),receipt);
                var intent=new RecordedIntent(step,data[168..200].ContainsAnyExcept((byte)0)
                    ?Convert.ToHexString(data[168..200]):null);
                Need(data.SequenceEqual(intent.bytes) && intent.Sha256==anchor,"unbound or noncanonical intent");
                return intent;
            }

            // Only the separately retained digest of the most recent intent
            // is trusted. Following the links must account for every item.
            internal static RecordedIntent[] Read(ulong last,int count,string anchor,Func<ulong,byte[]> load,
                CancellationToken cancel=default)
            {
                cancel.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(load);
                Need(count is >0 and <=RecordedBounds.Count && last>(ulong)count && Valid(anchor),"invalid intent history");
                var result=new RecordedIntent[count];
                for(int index=count-1;index>=0;index--)
                {
                    cancel.ThrowIfCancellationRequested();
                    ulong xid=last-(ulong)(count-1-index);
                    var entry=Parse(load(xid),anchor);
                    cancel.ThrowIfCancellationRequested();
                    var step=entry.Expected;
                    Need(xid==step.Xid && (index==0)==(entry.previous==null),"incomplete intent history");
                    if(index<count-1)
                    {
                        var next=result[index+1].Expected;
                        Need(step.Transfer.ImageSha256==next.OpeningSha256 &&
                            step.Generation<next.Generation && step.JournalBytes<next.JournalBytes,
                            "inconsistent intent sequence");
                    }
                    anchor=entry.previous!;
                    result[index]=entry;
                }
                return result;
            }
        }
    }
}

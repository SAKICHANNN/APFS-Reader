namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // A completed recorded session must fit the same checks as a
    // reopened one. Bound work before multiplying caller-provided lengths.
    internal static class RecordedBounds
    {
        internal const int Count=128;
        internal const long TotalBytes=256L<<20;
        internal static bool Window(int count,long bytes)
            =>count is >0 and <=Count && bytes>0 && bytes<=(1L<<30)/count;

        internal static long RecordBytes(int pages)=>checked(B+(long)pages*(8+2*B));
        internal static bool Fits(int count,long image,long journal,long previous,int pages)
            =>Window(count,image) && Window(count,journal) && pages is >0 and <=4096 &&
                pages<=2*image/B && previous>=0 && previous<=TotalBytes-RecordBytes(pages);
    }

    internal sealed partial class Revision
    {
        internal sealed partial class Publication
        {
            internal sealed record History(ExistingVolume First,Recovery Latest,int Transactions);

            // The owner supplies both endpoint hashes and independent record
            // pins in commit order. Read the newest first. An older transaction
            // must end exactly at the next one's start. A second interrupted
            // stage anywhere in the chain makes it ambiguous and is refused.
            internal static History RecoverHistory(ReadOnlySpan<byte> observed,string opening,string proposed,
                ReadOnlySpan<string> pins,Func<int,byte[]> load,CancellationToken cancel=default)
            {
                cancel.ThrowIfCancellationRequested();
                ArgumentNullException.ThrowIfNull(load);
                Need(observed.Length is >=(4<<20) and <=(128<<20) && observed.Length%B==0 &&
                    RecordedBounds.Window(pins.Length,observed.Length),
                    "recorded history bounds");
                string[] trust=pins.ToArray();
                var known=new HashSet<string>(StringComparer.Ordinal);
                static bool Hex(string? value)=>value is {Length:64} && value.All(char.IsAsciiHexDigitUpper);
                Need(Hex(opening) && Hex(proposed) && opening!=proposed &&
                    trust.All(pin=>Hex(pin) && known.Add(pin)),"invalid recorded history anchors");

                // Snapshot the observation before calling external storage.
                // Recover takes its own copy before the next reverse step.
                var frame=observed.ToArray();
                Recovery? latest=null;
                ExistingVolume? first=null;
                long total=0;
                try
                {
                    for(int i=trust.Length-1;i>=0;i--)
                    {
                        cancel.ThrowIfCancellationRequested();
                        byte[] data=load(i)??throw new InvalidDataException("Missing change record.");
                        cancel.ThrowIfCancellationRequested();
                        total+=data.Length;
                        Need(total<=RecordedBounds.TotalBytes,"recorded history length");
                        var step=Recover(frame,data,trust[i],cancel);
                        if(latest==null)
                        {
                            Need(step.Revised.DigestWithCancellation(cancel)==proposed,"wrong proposed image");
                            latest=step;
                        }
                        else
                            Need(step.AtRevised && !step.AtOriginal && first!=null &&
                                step.Revised.Checkpoint.Xid==first.Checkpoint.Xid,
                                "discontinuous recorded history");
                        first=step.Original;
                        if(i!=0)first.image.Read(0,frame);
                    }
                    Need(first!.DigestWithCancellation(cancel)==opening &&
                        latest!.Revised.Checkpoint.Xid-first.Checkpoint.Xid==(ulong)trust.Length,
                        "wrong history opening or transaction count");
                    cancel.ThrowIfCancellationRequested();
                    return new(first,latest!,trust.Length);
                }
                finally{Array.Clear(frame);}
            }
        }
    }
}

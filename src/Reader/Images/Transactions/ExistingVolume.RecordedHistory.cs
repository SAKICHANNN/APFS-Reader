namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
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
                    pins.Length is >0 and <=128 && (long)observed.Length*pins.Length<=1L<<30,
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
                        Need(total<=256L<<20,"recorded history length");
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

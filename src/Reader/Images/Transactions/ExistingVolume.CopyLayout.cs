using System.Security.Cryptography;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // A closed, immutable view. Plan the exact bytes of the *entire*
    // image, including free space and all retained checkpoint data.
    // No estimate, block list or zero range comes from the caller.
    internal sealed partial class CopyLayout
    {
        internal const int Unit=4<<20;
        readonly ExistingVolume source;
        readonly byte[]?[] hashes;
        readonly long[] remaining;
        internal long Length {get;}
        internal bool Framed {get;}
        internal string Digest {get;}
        internal long RequiredBytes=>remaining[0];
        internal static long ChargeCeiling(long bytes)=>checked((bytes+Unit-1)/Unit*Unit);

        internal CopyLayout(ExistingVolume view,CancellationToken cancel=default,Action<long,long>? progress=null,
            IncrementalHash? diskHash=null)
        {
            cancel.ThrowIfCancellationRequested();
            Framed=diskHash!=null;
            source=view;
            Length=view.Length;
            int count=checked((int)(ChargeCeiling(Length)/Unit));
            hashes=new byte[count][];
            remaining=new long[count+1];
            int seen=0;
            Digest=view.image.Hash(cancel,progress,(at,part)=>
            {
                Need(Index(at,part.Length)==seen,"out-of-order copy plan");
                diskHash?.AppendData(part);
                // NTFS can round allocation queries across the beginning
                // of the trailing GPT. Reserve and verify a short disk band
                // even when every APFS byte in it is zero.
                if(Framed && part.Length<Unit || part.ContainsAnyExcept((byte)0))
                    hashes[seen]=SHA256.HashData(part);
                seen++;
            });
            Need(seen==count && hashes[0]!=null,"incomplete copy plan");
            for(int i=count-1;i>=0;i--)
                remaining[i]=checked(remaining[i+1]+(hashes[i]==null?0:Unit));
        }

        int Index(long at,int length)
        {
            Need(at>=0 && at<Length && at%Unit==0 && length==Math.Min(Unit,Length-at),
                "unaligned or incomplete copy band");
            return checked((int)(at/Unit));
        }

        // Reserve a *whole* band even for a single byte, including a
        // short final band. Recheck the input immediately before I/O.
        internal (long Bytes,bool Skip) Match(long at,ReadOnlySpan<byte> part)
        {
            int i=Index(at,part.Length);
            if(hashes[i] is {} expected)
            {
                Span<byte> actual=stackalloc byte[32];
                SHA256.HashData(part,actual);
                Need(actual.SequenceEqual(expected),"changed copy band");
                return (remaining[i],false);
            }
            Need(!part.ContainsAnyExcept((byte)0),"unexpected data in zero band");
            return (remaining[i],true);
        }

        internal IEnumerable<(long At,long Bytes)> Holes()=>Gaps(null);

        IEnumerable<(long At,long Bytes)> Gaps(bool[]? touched)
        {
            bool Empty(int i)=>hashes[i]==null && touched?[i]!=true;
            for(int i=0;i<hashes.Length;)
            {
                if(!Empty(i)){i++;continue;}
                long start=(long)i*Unit;
                do{i++;}while(i<hashes.Length && Empty(i));
                yield return (start,Math.Min(Length,(long)i*Unit)-start);
            }
        }
    }
}

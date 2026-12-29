using Apfs.Reader;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class ChunkVolumeCases
    {
        // Exercise both the ordinary and the read-only lease on a flat image,
        // exact 4 and 8 GiB frame lengths, non-aligned data ends, and the
        // largest one-file payload the real catalog admits. No drive host.
        static int ReviewPages(int xid)=>xid switch
        {
            3=>(1<<20)-7,
            4=>(1<<21)-6,
            5=>1,
            6=>(1<<21)-7,
            7=>(1<<20)+3,
            8=>7,
            9=>(1<<20)+1,
            10=>2763302,
            _=>3
        };

        static void ReviewReceipt(ReopenSource original,ReopenReceipt r,string key)
        {
            Require(r is { Bytes:64L<<30, Xid:10, Disk:null } && key.Length==208,
                "flat 64 GiB review profile");
            Require(ChunkActiveImage.Supports(r.Bytes) && NativeVolumes.SizesMiB.Contains(65536) &&
                !NativeVolumes.DiskSizesMiB.Contains(65536) &&
                NativeVolumes.HistoryMatches(key,r.Xid,r.Bytes,r.Sha256) &&
                NativeVolumes.Replayable(7,r.Bytes) && !NativeVolumes.Replayable(8,r.Bytes) &&
                NativeVolumes.RequiresHistoryKey(r.Xid,r.Bytes),"flat profile and late history proof");
            Reject<InvalidDataException>(original.RequireEditableCopy,
                "the read-only lease cannot authorize an editable copy");
            Reject<InvalidDataException>(()=>original.ImportInto(null!,null!,null!),
                "review-only lease refuses import before accessing the destination");
            byte[] b=Convert.FromBase64String(key.Replace('-','+').Replace('_','/'));
            Require(b.AsSpan(0,8).SequenceEqual("APFSHK04"u8) &&
                ReadUInt16LittleEndian(b.AsSpan(8))==64,"review history version and geometry");
            int high=ReadUInt16LittleEndian(b.AsSpan(10));
            for(int i=0;i<8;i++)
            {
                int n=0;
                for(int bit=0;bit<20;bit++)
                {
                    int pos=i*20+bit;
                    n|=((b[48+pos/8]>>(pos%8))&1)<<bit;
                }
                n|=((high>>(i*2))&3)<<20;
                Require(n==ReviewPages(i+3)+7,"independent 22-bit frame length");
                int j=i;
                var oversize=ChangeReceipt(key,a=>a[10+j/4]|=(byte)(3<<(2*(j%4))));
                Require(!ChunkVolume.MatchesHistoryKey(oversize,r.Xid,r.Bytes,r.Sha256),
                    "reject impossible width at frame "+i);
            }
            foreach(var changed in new[]{ChangeReceipt(key,a=>a[7]=(byte)'3'),
                ChangeReceipt(key,a=>a[8]=16),ChangeReceipt(key,a=>a[9]=1),
                ChangeReceipt(key,a=>a[11]&=0x3f)})
                Require(!ChunkVolume.MatchesHistoryKey(changed,r.Xid,r.Bytes,r.Sha256),
                    "profile, capacity or final block counter mismatch");
            Require(!ChunkVolume.MatchesHistoryKey(key,r.Xid,16L<<30,r.Sha256),
                "64 GiB history does not fit a 16 GiB image");
            // The seventh length's high bit changes a retained slot to a
            // smaller but otherwise legal width. Replay must compare it to
            // the real catalog, even with a well-formed receipt.
            string stale=ChangeReceipt(key,a=>a[11]^=0x10);
            Require(ChunkVolume.MatchesHistoryKey(stale,r.Xid,r.Bytes,r.Sha256),
                "plausible but stale 64 GiB history");
            Reject<InvalidDataException>(()=>original.PrepareChunks(stale),"stale retained slot header");
        }
    }
}

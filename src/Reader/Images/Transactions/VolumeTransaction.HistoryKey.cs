using System.Security.Cryptography;

namespace Apfs.Reader.Transactions;

internal sealed partial class VolumeTransaction
{
    // 124-byte payload, then a 32-byte checksum. Little endian. Each of
    // the five lengths is a claim, never an address or allocation permit.
    // The complete image digest also binds UUIDs, label and unused bytes.
    const int KeyPayload=124,KeyBytes=KeyPayload+32,KeyChars=208,KeyFrames=5;
    static ReadOnlySpan<byte> KeyVersion=>"APFSHK01"u8;
    readonly bool anchorOnly;

    /// <summary>
    /// Issue only for a native output candidate. Release to the user AFTER
    /// successful publication and keep separately from the image. This is
    /// a transcription checksum, not a signature or proof of provenance.
    /// </summary>
    internal string HistoryKey()
    {
        Need(!anchorOnly && policy==Policy.Volume && Generation is >LastReplayableXid and <int.MaxValue &&
            frames.Length==History,"该事务不能生成高代接续凭据。");
        VerifyFrames(work,Generation,Generation-2);
        var key=new byte[KeyBytes];
        KeyVersion.CopyTo(key);
        W32(key,8,Origin.MiB);
        W32(key,12,Generation);
        Convert.FromHexString(FinalSha256).CopyTo(key,16);
        for(int i=0;i<KeyFrames;i++)
        {
            var f=frames[i+1];
            Need(f.Start==VolumeStart(f.Number) && f.Number==Generation-4+i,"unexpected native slot");
            W32(key,48+i*4,f.End-f.Start);
        }
        W64(key,68,NextObjectId);
        W64(key,76,Modified);
        W64(key,84,rootChanged);
        W64(key,92,U64(Page(0),88));
        W64(key,100,U64(Page(0),984));
        W64(key,108,U64(Page(Current.Header),224));
        W64(key,116,U64(Page(Current.Header),232));
        SHA256.HashData(key.AsSpan(0,KeyPayload),key.AsSpan(KeyPayload));
        return Convert.ToBase64String(key).Replace('+','-').Replace('/','_');
    }

    // Early UI check only. Matching syntax and the independent publication
    // fields does not authorize a source. Recheck the physical file and all
    // surviving native state before constructing a predecessor.
    internal static bool MatchesHistoryKey(string? trustedKey,int xid,long bytes,string? sha256)=>
        ParseKey(trustedKey,xid,bytes,sha256)!=null;

    static byte[]? ParseKey(string? text,int xid,long bytes,string? sha256)
    {
        if(text is not {Length:KeyChars} || !text.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            xid is <=LastReplayableXid or int.MaxValue ||
            bytes is not (4L<<20) and not (16L<<20) and not (64L<<20) and not (128L<<20) ||
            sha256 is not {Length:64} || !sha256.All(char.IsAsciiHexDigit))return null;
        var key=new byte[KeyBytes];
        if(!Convert.TryFromBase64String(text.Replace('-','+').Replace('_','/'),key,out int n) || n!=KeyBytes ||
            !key.AsSpan(0,8).SequenceEqual(KeyVersion) || I32(key,8)!=bytes>>20 || I32(key,12)!=xid ||
            !key.AsSpan(16,32).SequenceEqual(Convert.FromHexString(sha256)) ||
            !key.AsSpan(KeyPayload).SequenceEqual(SHA256.HashData(key.AsSpan(0,KeyPayload))))return null;
        int width=SlotPages(SingleChunkLayout.For(I32(key,8)));
        for(int i=0;i<KeyFrames;i++)
            if(I32(key,48+i*4)<7 || I32(key,48+i*4)>width)return null;
        ulong high=U64(key,68),stamp=U64(key,76),root=U64(key,84);
        if(high is <16 or >IdMask || stamp>long.MaxValue-2 || root==0 || root>stamp ||
            U64(key,92)<SingleChunkLayout.FirstNode || U64(key,100)==0 || U64(key,108)<U64(key,116) ||
            U64(key,108)-U64(key,116)!=(ulong)(I32(key,64)-2))return null;
        return key;
    }
}

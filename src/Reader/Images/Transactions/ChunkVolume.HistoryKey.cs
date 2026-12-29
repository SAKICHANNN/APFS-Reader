using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader.Transactions;

internal sealed partial class ChunkVolume
{
    // Keep the same transcription length as the single-chunk receipt but
    // use a distinct format marker. The 8 lengths cover all allocator input
    // frames. This checksum detects transcription errors, not provenance.
    const int KeyPayload=124,KeyBytes=KeyPayload+32,KeyFrames=8;
    // History decoding and admission of a writable drive are separate.
    // The 64 GiB layout can be replayed without creating a writable stage.
    internal static bool SupportsHistory(long bytes)=>bytes==64L<<30 || ChunkActiveImage.Supports(bytes);
    static int WidthBits(long bytes)=>bytes switch
    {
        64L<<30=>22,
        (4096L<<20) or (16384L<<20)=>20,
        _=>16
    };
    static ReadOnlySpan<byte> KeyVersion(long bytes)=>WidthBits(bytes) switch
    {
        22=>"APFSHK04"u8,
        20=>"APFSHK03"u8,
        _=>"APFSHK02"u8
    };

    internal string HistoryKey(string publishedSha)
    {
        Need(delta!=null && Verification.Mode==ChunkReadMode.Full &&
            Xid is >=KeyFrames and <int.MaxValue && frames.Length==KeyFrames &&
            SupportsHistory(Layout.Length) && publishedSha is {Length:64} &&
            publishedSha.All(char.IsAsciiHexDigit),"cannot issue a multi-chunk history key");
        var key=new byte[KeyBytes];
        KeyVersion(Layout.Length).CopyTo(key);
        int bits=WidthBits(Layout.Length);
        if(bits==22)WriteUInt16LittleEndian(key.AsSpan(8),checked((ushort)(Layout.MiB/1024)));
        else WriteInt32LittleEndian(key.AsSpan(8),Layout.MiB);
        WriteInt32LittleEndian(key.AsSpan(12),(int)Xid);
        Convert.FromHexString(publishedSha).CopyTo(key,16);
        for(int i=0;i<KeyFrames;i++)
        {
            var f=frames[i];
            Need(f.Xid==Xid-KeyFrames+1+i &&
                f.Start==(f.Xid==1?Layout.Catalog:Layout.VolumeStart(f.Xid)),"wrong allocation frame");
            StoreWidth(key,i,f.End-f.Start,bits);
        }
        if(bits==16)WriteInt32LittleEndian(key.AsSpan(64),Layout.VolumeWidth);
        Put(key,68,NextObjectId);
        Put(key,76,Modified);
        Put(key,84,states[^1].RootChanged);
        var zero=View.Page(0);
        var header=View.Page(frames[^1].End-3);
        Put(key,92,U64(zero,88));
        Put(key,100,U64(zero,984));
        Put(key,108,U64(header,224));
        Put(key,116,U64(header,232));
        SHA256.HashData(key.AsSpan(0,KeyPayload),key.AsSpan(KeyPayload));
        var text=Convert.ToBase64String(key).Replace('+','-').Replace('/','_');
        Need(MatchesHistoryKey(text,(int)Xid,Layout.Length,publishedSha),"invalid generated history key");
        return text;
    }

    internal static bool MatchesHistoryKey(string? text,int xid,long bytes,string? sha)=>
        ParseKey(text,xid,bytes,sha)!=null;

    static byte[]? ParseKey(string? text,int xid,long bytes,string? sha)
    {
        if(text is not {Length:208} || !text.All(c=>char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ||
            xid is <KeyFrames or int.MaxValue || !SupportsHistory(bytes) ||
            sha is not {Length:64} || !sha.All(char.IsAsciiHexDigit))return null;
        var key=new byte[KeyBytes];
        if(!Convert.TryFromBase64String(text.Replace('-','+').Replace('_','/'),key,out int n) || n!=KeyBytes ||
            !key.AsSpan(0,8).SequenceEqual(KeyVersion(bytes)) ||
            (WidthBits(bytes)==22?ReadUInt16LittleEndian(key.AsSpan(8))!=bytes>>30:
             ReadInt32LittleEndian(key.AsSpan(8))!=bytes>>20) ||
            ReadInt32LittleEndian(key.AsSpan(12))!=xid ||
            !key.AsSpan(16,32).SequenceEqual(Convert.FromHexString(sha)) ||
            !key.AsSpan(KeyPayload).SequenceEqual(SHA256.HashData(key.AsSpan(0,KeyPayload))))return null;
        var g=ChunkLayout.For((int)(bytes>>20));
        int bits=WidthBits(bytes);
        if(g.VolumeWidth>=(1<<bits) ||
            (bits==16 && ReadInt32LittleEndian(key.AsSpan(64))!=g.VolumeWidth))return null;
        for(int i=0;i<KeyFrames;i++)
        {
            int width=Width(key,i);
            if(xid-KeyFrames+1+i==1?width!=g.First-g.Catalog:width<7 || width>g.VolumeWidth)return null;
        }
        ulong high=U64(key,68),stamp=U64(key,76),root=U64(key,84);
        if(high<16 || high>=(1UL<<60) || stamp>long.MaxValue-2 || root==0 || root>stamp ||
            U64(key,92)<1030 || U64(key,100)==0 || U64(key,108)<U64(key,116) ||
            U64(key,108)-U64(key,116)!=(ulong)(Width(key,KeyFrames-1)-2))return null;
        return key;
    }

    // APFSHK02 keeps the previous eight UInt16s and the geometry guard.
    // APFSHK03 dedicates those same 20 bytes to eight little-endian
    // 20-bit lengths. Geometry comes from the verified size, never the key.
    // APFSHK04 stores the capacity in GiB at bytes 8..9. Bytes 10..11
    // contain the upper two bits of each of the eight lengths, oldest
    // first. All counters and the independent image digest stay in place.
    static void StoreWidth(Span<byte> key,int index,int pages,int bits)
    {
        Need(pages>0 && pages<(1<<bits),"invalid allocation history length");
        if(bits==16)
        {
            WriteUInt16LittleEndian(key[(48+index*2)..],checked((ushort)pages));
            return;
        }
        if(bits==22)
        {
            key[10+index/4]|=(byte)((pages>>20)<<(2*(index%4)));
            pages&=(1<<20)-1;
        }
        Span<byte> pair=key.Slice(48+index/2*5,5);
        if((index&1)==0)
        {
            WriteUInt16LittleEndian(pair,(ushort)(pages&65535));
            pair[2]=(byte)(pages>>16);
        }
        else
        {
            pair[2]|=(byte)((pages&15)<<4);
            WriteUInt16LittleEndian(pair[3..],(ushort)(pages>>4));
        }
    }

    static int Width(byte[] key,int index)
    {
        if(key[7]=='2')return ReadUInt16LittleEndian(key.AsSpan(48+2*index));
        var pair=key.AsSpan(48+index/2*5,5);
        int low=(index&1)==0?ReadUInt16LittleEndian(pair)|((pair[2]&15)<<16):
            (pair[2]>>4)|(ReadUInt16LittleEndian(pair[3..])<<4);
        int high=key[7]=='4'?(key[10+index/4]>>(2*(index%4)))&3:0;
        return low|(high<<20);
    }
}

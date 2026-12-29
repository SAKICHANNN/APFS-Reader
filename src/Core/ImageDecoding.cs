using System.IO.Compression;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

internal static class ImageDecoding
{
    // Incompressible input can grow; independent hard bounds in both directions.
    internal const int MaxOutput=8*1024*1024,MaxInput=9*1024*1024;

    // The regular DeflateStream API may buffer beyond the end of a member.
    // Keep the last byte separate. The decoder must request it to finish,
    // and a request for more input means that the member was truncated.
    sealed class OneMember(byte[] bytes):Stream
    {
        int at;
        public override bool CanRead=>true;
        public override bool CanSeek=>false;
        public override bool CanWrite=>false;
        public override long Length=>bytes.Length;
        public override long Position{get=>at;set=>throw new NotSupportedException();}
        public override void Flush(){}
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long value)=>throw new NotSupportedException();
        public override void Write(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
        public override int Read(byte[] buffer,int offset,int count)=>Read(buffer.AsSpan(offset,count));
        public override int Read(Span<byte> target)
        {
            if(target.IsEmpty)return 0;
            Need(at<bytes.Length,"Zlib 流被截断。");
            int n=Math.Min(target.Length,Math.Max(1,bytes.Length-at-1));
            bytes.AsSpan(at,n).CopyTo(target);
            at+=n;
            return n;
        }
    }

    internal static byte[] Zlib(byte[] input,int expected)
    {
        Need(input.Length is >=6 and <=MaxInput && expected is >0 and <=MaxOutput,"Zlib 块超出支持范围。");
        using var reader=new OneMember(input);
        using var stream=new ZLibStream(reader,CompressionMode.Decompress);
        var result=GC.AllocateUninitializedArray<byte>(expected);
        try{stream.ReadExactly(result);}
        catch(EndOfStreamException){throw new InvalidDataException("Zlib 文件提前结束。");}
        Need(stream.ReadByte()==-1 && reader.Position==input.Length,"Zlib 数据长度不符或有多余内容。");
        return result;
    }

    internal static byte[] Adc(ReadOnlySpan<byte> src,int expected)
    {
        Need(src.Length is >0 and <=MaxInput && expected is >0 and <=MaxOutput,"ADC 块超出支持范围。");
        var output=GC.AllocateUninitializedArray<byte>(expected);
        int pos=0;
        while(!src.IsEmpty)
        {
            int code=src[0];
            src=src[1..];
            if((code&128)!=0)
            {
                int count=1+(code&127);
                Need(count<=src.Length && count<=output.Length-pos,"ADC 原文被截断或超出范围。");
                src[..count].CopyTo(output.AsSpan(pos));
                pos+=count;src=src[count..];
                continue;
            }
            bool wide=code>=64;
            int n=wide?4+(code&63):3+(code>>2);
            Need(src.Length>=(wide?2:1) && n<=output.Length-pos,"ADC 引用被截断或超出范围。");
            int back=1+(wide?(src[0]<<8)+src[1]:((code&3)<<8)+src[0]);
            Need(back<=pos,"ADC 引用了尚未生成的字节。");
            src=src[(wide?2:1)..];
            for(int i=0;i<n;i++,pos++)output[pos]=output[pos-back];
        }
        Need(pos==expected,"ADC 解码长度不符。");
        return output;
    }
}

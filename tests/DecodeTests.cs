using Apfs.Core;
using System.IO.Compression;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void DecoderCases()
    {
        Require(Bytes.Crc32("123456789"u8)==0xcbf43926 && Bytes.Crc32([])==0,"IEEE CRC-32");
        var rng=new Random(5031);
        byte[] randomInput=new byte[10007];
        rng.NextBytes(randomInput);
        uint crc=uint.MaxValue;
        foreach(byte octet in randomInput)
        {
            crc^=octet;
            for(int k=0;k<8;k++)crc=(crc>>1)^((crc&1)==0?0:0xedb88320u);
        }
        for(int i=0;i<randomInput.Length;i+=73)
            Require(Bytes.Crc32(randomInput.AsSpan(i),Bytes.Crc32(randomInput.AsSpan(0,i)))==~crc,"split CRC-32");
        foreach(int n in new[]{1,1024,8191,8192,8193,65536,65537,1024*1024,ImageDecoding.MaxOutput})
        {
            byte[] original=new byte[n];
            rng.NextBytes(original);
            using var stream=new MemoryStream();
            using(var enc=new ZLibStream(stream,CompressionLevel.Fastest,true))enc.Write(original);
            var data=stream.ToArray();
            Console.WriteLine($"codec data {n} bytes stored {data.Length} limit {ImageDecoding.MaxInput}");
            Require(ImageDecoding.Zlib(data,n).AsSpan().SequenceEqual(original),"zlib complete "+n);
            if(n>65537)continue;
            void Invalid(byte[] test,string reason)=>Reject<InvalidDataException>(()=>ImageDecoding.Zlib(test,n),reason);
            Invalid([..data,0],"zlib trailing byte");
            Invalid([..data,..data[^4..]],"duplicated Adler-32");
            Invalid([..data,..data],"extra zlib member");
            Invalid(data[..^1],"truncated trailer");
            Invalid(data[..^5],"truncated member");
            Reject<InvalidDataException>(()=>ImageDecoding.Zlib(data,n-1),"inflated length larger than declared");
            Reject<InvalidDataException>(()=>ImageDecoding.Zlib(data,n+1),"inflated length shorter than declared");
            data[^1]^=1;
            Invalid(data,"inconsistent Adler-32");
        }
        Require(ImageDecoding.Adc([128,1,0,0,64,0,0],8).All(v=>v==1),"ADC repeated byte");
        Reject<InvalidDataException>(()=>ImageDecoding.Zlib(new byte[ImageDecoding.MaxInput+1],1),"zlib input cap");
        Reject<InvalidDataException>(()=>ImageDecoding.Zlib(new byte[6],ImageDecoding.MaxOutput+1),"zlib output cap");
        Require(ImageDecoding.Adc([129,10,11,4,1],6).AsSpan().SequenceEqual(new byte[]{10,11,10,11,10,11}),"ADC overlapping copy");
        foreach(byte[] b in new byte[][]{[128],[0],[0,0],[64,0],[64,0,0],[128,0,0,1],[133,0,0],[132,0,0,0,0,0]})
            Reject<InvalidDataException>(()=>ImageDecoding.Adc(b,4),"ADC missing input, history or overflow");
        byte[] sample=new byte[1048576+12];
        "bvx-"u8.CopyTo(sample);
        WriteInt32LittleEndian(sample.AsSpan(4),sample.Length-12);
        rng.NextBytes(sample.AsSpan(8,sample.Length-12));
        "bvx$"u8.CopyTo(sample.AsSpan(sample.Length-4));
        Require(NativeDecoder.Decode(sample,1048576,EncodingKind.Lzfse).AsSpan().SequenceEqual(sample.AsSpan(8,1048576)),"large LZFSE member");
        Reject<InvalidDataException>(()=>NativeDecoder.Decode(sample,1048575,EncodingKind.Lzfse),"LZFSE expansion overflow");
        Reject<InvalidDataException>(()=>NativeDecoder.Decode(sample[..^1],1048576,EncodingKind.Lzfse),"truncated LZFSE");
        Reject<InvalidDataException>(()=>NativeDecoder.Decode([..sample,0],1048576,EncodingKind.Lzfse),"extra data after LZFSE");
        // "udif" repeated 16,385 times. Python bz2 and LZMA2 with XZ CRC32, CRC64 and SHA-256.
        byte[] result=new byte[4*16385];
        for(int i=0;i<result.Length;i+=4)"udif"u8.CopyTo(result.AsSpan(i));
        foreach(var (kind,encoded) in new (EncodingKind,string)[]{
            (EncodingKind.Bzip2,"QlpoOTFBWSZTWcLr83wAgAGBgAUgAgAgAFBmmgUqPTQADQAD8AA0AA4XckU4UJDC6/N8"),
            (EncodingKind.Xz,"/Td6WFoAAAFpIt42AgAhARYAAAB0L+Wj4QADAFFdADqZCXHgVuMI1U9RX/BkMUvz18FJ4s+rRhoSRncEIAx2F0hGeXuHNIRxN3f5+cTrmgIlsg91p4kpPg1yqsihJTCjHKR8WhYzsrxPtNujWClmAAAAAACYKFwfAAFphIAEAAD6gphCPjANiwIAAAAAAVla"),
            (EncodingKind.Xz,"/Td6WFoAAATm1rRGAgAhARYAAAB0L+Wj4QADAFFdADqZCXHgVuMI1U9RX/BkMUvz18FJ4s+rRhoSRncEIAx2F0hGeXuHNIRxN3f5+cTrmgIlsg91p4kpPg1yqsihJTCjHKR8WhYzsrxPtNujWClmAAAAAACpLIeOQiDM8AABbYSABAAA7MAJ2bHEZ/sCAAAAAARZWg=="),
            (EncodingKind.Xz,"/Td6WFoAAArh+wyhAgAhARYAAAB0L+Wj4QADAFFdADqZCXHgVuMI1U9RX/BkMUvz18FJ4s+rRhoSRncEIAx2F0hGeXuHNIRxN3f5+cTrmgIlsg91p4kpPg1yqsihJTCjHKR8WhYzsrxPtNujWClmAAAAAACVTkEWeMF0Y03t50zvHDIqbQOcod4CecfO/BmZH5DP2QABhQGEgAQA7ocqV7bp3xwCAAAAAApZWg=="),
        })
        {
            byte[] packed=Convert.FromBase64String(encoded);
            int length=result.Length;
            Parallel.For(0,16,_=>Require(NativeDecoder.Decode(packed,length,kind).AsSpan().SequenceEqual(result),"complete "+kind));
            void Bad(byte[] sample,int wanted)=>Reject<InvalidDataException>(()=>NativeDecoder.Decode(sample,wanted,kind),"invalid "+kind);
            Bad(packed,length-1);
            Bad(packed,length+1);
            Bad([..packed,0],length);
            Bad([..packed,..packed],length);
            for(int j=0;j<packed.Length;j++)Bad(packed[..j],length);
            packed[packed.Length/2]^=4;
            Bad(packed,length);
        }
        Console.WriteLine("PASS  exact zlib, ADC, Bzip2, XZ and LZFSE member boundaries");
    }
}

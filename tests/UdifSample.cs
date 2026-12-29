using System.IO.Compression;
using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    // Independent synthetic fixture with a prefix before the data fork, nonzero
    // table base inside it, and trailing bytes between payload / XML / trailer.
    sealed class UdifSample
    {
        public readonly byte[] Data,Table,Tail=new byte[512];
        public const int Lead=37,Prefix=19,After=23,Block=128*1024;
        public UdifSample(byte[] expanded)
        {
            if(expanded.Length%Block!=0)throw new ArgumentException();
            int blocks=expanded.Length/Block;
            var t=Table=new byte[204+40*(blocks+1)];
            "mish"u8.CopyTo(t);
            U(t,4,1); L(t,16,expanded.Length/512); L(t,24,Prefix);
            U(t,32,Block/512); U(t,200,(uint)blocks+1);
            Seal(t,64,expanded);
            using var fork=new MemoryStream();
            for(int i=0;i<=blocks;i++)
            {
                int at=204+i*40;
                L(t,at+8,i*(Block/512));
                if(i==blocks){U(t,at,uint.MaxValue);break;}
                long before=fork.Position;
                using(var enc=new ZLibStream(fork,CompressionLevel.Fastest,true))
                    enc.Write(expanded.AsSpan(i*Block,Block));
                U(t,at,0x80000005);
                L(t,at+16,Block/512);L(t,at+24,before);L(t,at+32,fork.Position-before);
            }
            Data=new byte[Lead+Prefix+fork.Length+After];
            fork.ToArray().CopyTo(Data,Lead+Prefix);
            "koly"u8.CopyTo(Tail);
            U(Tail,4,4);U(Tail,8,512);U(Tail,12,1);
            L(Tail,24,Lead);L(Tail,32,Prefix+fork.Length);
            U(Tail,56,1);U(Tail,60,1);
            Seal(Tail,80,Data.AsSpan(Lead,checked((int)fork.Length+Prefix)));
            Seal(Tail,352,t.AsSpan(72,4));
            L(Tail,216,Data.Length);U(Tail,488,1);L(Tail,492,expanded.Length/512);
        }
        public static void U(byte[] data,int pos,uint value)=>WriteUInt32BigEndian(data.AsSpan(pos),value);
        public static void L(byte[] data,int pos,long value)=>WriteInt64BigEndian(data.AsSpan(pos),value);
        static void Seal(byte[] data,int at,ReadOnlySpan<byte> input)
        {
            U(data,at,2);U(data,at+4,32);U(data,at+8,Bytes.Crc32(input));
        }
        public byte[] Build(Action<byte[],byte[]>? mutate=null,Func<string,string>? transform=null)
        {
            byte[] tail=Tail.ToArray(),table=Table.ToArray();
            mutate?.Invoke(tail,table);
            string doc="<plist version=\"1.0\"><dict><key>resource-fork</key><dict><key>blkx</key><array><dict>"+
                "<key>Data</key><data>"+Convert.ToBase64String(table)+"</data></dict></array></dict></dict></plist>";
            var xml=Bytes.Utf8.GetBytes(transform?.Invoke(doc)??doc);
            L(tail,224,xml.Length);
            return [..Data,..xml,0,1,2,..tail];
        }
    }
}

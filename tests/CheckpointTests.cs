using static System.Buffers.Binary.BinaryPrimitives;
using Apfs.Core;
namespace Apfs.Tests;

internal static partial class Suite
{
    // Reseal a metadata page from the synthetic fixture. Malformed structure
    // must be rejected even when the APFS metadata checksum is intact.
    static void FixtureChecksum(Span<byte> page)
    {
        const ulong m=uint.MaxValue;
        ulong sum=0,weighted=0;
        for(int i=8;i<page.Length;i+=4)
        {
            sum=(sum+ReadUInt32LittleEndian(page[i..]))%m;
            weighted=(weighted+sum)%m;
        }
        ulong first=m-(sum+weighted)%m;
        WriteUInt32LittleEndian(page,(uint)first);
        WriteUInt32LittleEndian(page[4..],(uint)(m-(sum+first)%m));
        Require(Bytes.Valid(page),"test page checksum");
    }
    static void CheckpointCases(byte[] original)
    {
        static void Set(byte[] image,int block,int field,long value,bool narrow=false)
        {
            var page=image.AsSpan(4096*block,4096);
            if(narrow)WriteUInt32LittleEndian(page[field..],(uint)value);
            else WriteInt64LittleEndian(page[field..],value);
            FixtureChecksum(page);
        }
        void Invalid(string title,Action<byte[]> change)
        {
            var b=(byte[])original.Clone();
            change(b);
            using var src=new BufferSource(b);
            Reject<InvalidDataException>(()=>new Container(src),title);
        }
        Invalid("reserved region overlap",b=>Set(b,0,120,5));
        Invalid("non-contiguous checkpoint data",b=>Set(b,0,108,0x80000008,true));
        Invalid("checkpoint descriptor next",b=>Set(b,2,128,1,true));
        Invalid("checkpoint data next",b=>Set(b,2,132,8,true));
        Invalid("checkpoint data start",b=>Set(b,2,144,8,true));
        Invalid("inconsistent checkpoint geometry",b=>Set(b,2,120,10));
        Invalid("mapping outside data ring",b=>
        {
            Set(b,1,36,1,true);
            Set(b,1,48,4096,true);
            Set(b,1,72,10);
        });
        var altered=(byte[])original.Clone();
        Set(altered,0,120,130);
        Set(altered,2,120,130);
        using var test=new BufferSource(altered);
        var view=Open(test);
        Require(view.Find("欢迎使用.txt") is {Readable:false,Problem:"文件区段指向检查点保留区。"},
            "reserved checkpoint block cannot masquerade as a file");
        Require(view.NeedsAttention && view.Find("读取测试/内联压缩.txt")!.Readable,"isolated damage");
        Console.WriteLine("PASS  protected APFS checkpoint ranges and resealed malformed records");
        var embedded=(byte[])original.Clone();
        using var inline=new BufferSource(embedded);
        var separate=Open(inline);
        var selected=separate.Find("读取测试/内联压缩.txt")!;
        int at=embedded.AsSpan().IndexOf("fpmc"u8);
        Require(at>0 && at<130*4096,"inline compressed record position");
        long before=inline.Reads;
        var one=new byte[1];
        separate.Read(selected,0,one);
        separate.Read(selected,0,one);
        Require(inline.Reads>=before+2,"two independent reads of an embedded payload");
        embedded[at+22]^=1;
        FixtureChecksum(embedded.AsSpan(at/4096*4096,4096));
        Reject<IOException>(()=>separate.Read(selected,0,one),"changed inline page before decode");
        Require(separate.Faulted,"mismatched embedded page disconnected the session");
        Console.WriteLine("PASS  independently reread embedded data, stopped on resealed page substitution");
    }
}

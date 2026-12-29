using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using static Apfs.Core.Bytes;
namespace Apfs.Core;

// Some small compressed files keep decmpfs in its own attribute stream.
// No content blocks are fetched merely to enumerate the directory.
internal sealed class ExternalCompression(Content stream,int storedLength,int length) : Content
{
    internal override ExtentData? Mapping=>stream.Mapping;
    internal override AllocationCheck Allocation=>stream.Allocation;
    internal override string Description=>stream is Embedded?"内联压缩":"压缩属性流";
    internal override void Read(ISource source,long offset,Span<byte> buffer)
    {
        byte[] packed=new byte[storedLength];
        stream.Read(source,0,packed);
        ReadOnlySpan<byte> b=packed;
        Need(b[..4].SequenceEqual("fpmc"u8) && b.I64(8)==length && b.U32(4) is 1 or 3 or 7 or 9 or 11 or 13,
            "压缩头与原始文件记录不一致。");
        var decoded=Compression.Decode((int)b.U32(4),packed[16..],length);
        decoded.AsSpan(checked((int)offset),buffer.Length).CopyTo(buffer);
    }
}

internal sealed partial class Compression : Content
{
    const int Unit=65536;
    readonly int algorithm;
    readonly Content fork;
    internal override ExtentData? Mapping=>fork.Mapping;
    internal override AllocationCheck Allocation=>fork.Allocation;
    readonly long forkSize,length;
    internal override string Description=>algorithm switch { 4=>"Zlib 资源分支",8=>"LZVN 资源分支",
        12=>"LZFSE 资源分支",14=>"LZBITMAP 资源分支",_=>"存储资源分支" };
    internal Compression(int algorithm,Content fork,long forkSize,long length)
    {
        Need(algorithm is 4 or 8 or 10 or 12 or 14 && forkSize is >0 and <=uint.MaxValue &&
            length>0 && length<=uint.MaxValue*16L,"压缩资源分支的方式或长度无效。");
        this.algorithm=algorithm;this.fork=fork;this.forkSize=forkSize;this.length=length;
    }

    internal static Content Open(FileTree owner,FileTree.Forks attr,ref long size,ulong id,bool clone)
    {
        ReadOnlySpan<byte> b=attr.Compression;
        Need(b.Length>=16 && b[..4].SequenceEqual("fpmc"u8),"压缩文件头无效。");
        long logical=b.I64(8);
        Need(logical>0 && logical<=uint.MaxValue*16L && (size==0 || size==logical),"压缩文件原始大小不符。");
        size=logical;
        int codec=checked((int)b.U32(4));
        if(codec is not (1 or 3 or 4 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14))
            throw new NotSupportedException("暂不支持此压缩算法（"+codec+"）。");
        if(codec is 7 or 8 or 11 or 12 && !NativeDecoder.Available)throw new NotSupportedException("此版本缺少 LZVN / LZFSE 解码组件。");
        if((codec&1)!=0)
        {
            Need(size<=Unit && attr.Packed is {Length:>16},"内联压缩文件大小无效。");
            if(codec==1)Need(size+16==attr.Packed!.Length,"类型 1 数据长度不符。");
            if(codec==9)Need(size+17==attr.Packed!.Length,"原始数据长度不符。");
            return new ExternalCompression(attr.Packed!,attr.Packed!.Length,(int)size);
        }
        long n=attr.Resource?.Length??attr.ResourceSize;
        Need(n>0 && n<=uint.MaxValue && (attr.Resource!=null||attr.ResourceId!=0),"缺少有效的资源分支。");
        Content fork=attr.Resource==null?owner.Stream(attr.ResourceId,n,attributeOwner:id,clone:clone):attr.Resource;
        return new Compression(codec,fork,n,size);
    }

    internal static byte[] Decode(int codec,byte[] bytes,int expected)
    {
        Need(bytes.Length>0 && expected is >0 and <=Unit,"压缩块大小无效。");
        if(codec==1)
        {
            Need(bytes.Length==expected,"类型 1 数据长度不符。");
            return bytes;
        }
        bool plain=codec switch
        {
            3 or 4=>(bytes[0]&15)==15,7 or 8=>bytes[0]==6,11 or 12 or 13 or 14=>bytes[0]==255,
            9 or 10=>bytes[0]==0xcc,_=>false
        };
        if(plain)
        {
            Need(bytes.Length==expected+1,"压缩标记后的数据大小不符。");
            return bytes[1..];
        }
        if(codec is 3 or 4)return ImageDecoding.Zlib(bytes,expected);
        if(codec is 13 or 14)
        {
            var output=GC.AllocateUninitializedArray<byte>(expected);
            BitmapCompression.Expand(bytes,output);
            return output;
        }
        Need(codec is 7 or 8 or 11 or 12,"压缩方式或原始数据标记无效。");
        return NativeDecoder.Decode(bytes,expected,codec is 7 or 8?EncodingKind.Lzvn:EncodingKind.Lzfse);
    }

    void ReadFork(ISource source,long offset,Span<byte> buffer)
    {
        Bounds.Require(forkSize,offset,buffer.Length);
        fork.Read(source,offset,buffer);
    }
}

internal enum EncodingKind{Lzfse=0,Lzvn=1,Bzip2=2,Xz=3}

internal static class NativeDecoder
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    delegate int DecodeFn(byte[] compressed,int compressedCount,[Out]byte[] target,int actual,EncodingKind kind);
    static readonly DecodeFn? Handler=Load();
    internal static bool Available=>Handler!=null;
    static DecodeFn? Load()
    {
        if(!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture!=Architecture.X64)return null;
        string path=Path.Combine(AppContext.BaseDirectory,"Apfs.Decode.dll");
        string? expected=typeof(NativeDecoder).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a=>a.Key=="ApfsCodec")?.Value;
        if(expected==null || expected.Length!=64)return null;
        try
        {
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(file.Length is <4096 or >4194304 ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(file)),expected,StringComparison.OrdinalIgnoreCase))
                return null;
            if(!NativeLibrary.TryLoad(path,out var module))return null;
            if(NativeLibrary.TryGetExport(module,"apfs_decode_v2",out var pointer))return Marshal.GetDelegateForFunctionPointer<DecodeFn>(pointer);
            NativeLibrary.Free(module);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or BadImageFormatException){return null;}
        return null;
    }
    public static byte[] Decode(byte[] bytes,int expected,EncodingKind kind)
    {
        Need(bytes.Length is >0 and <=ImageDecoding.MaxInput && expected is >0 and <=ImageDecoding.MaxOutput &&
            (kind!=EncodingKind.Lzvn || expected<=65536 && bytes.Length<=69632),"压缩块超出支持范围。");
        byte[] data=new byte[expected+1];
        Need(Handler?.Invoke(bytes,bytes.Length,data,expected,kind)==expected,"压缩数据未通过完整解码。");
        return data[..expected];
    }
}

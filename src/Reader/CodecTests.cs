using Apfs.Core;
namespace Apfs.Reader;

public sealed record DecoderStatus(string Name,bool Passed,string? Problem);

internal static class CodecTests
{
    // Independent encoders used for these very small, non-private samples:
    // Apple lzfse e634ca58 (the LZVN payload and an LZFSE v2 frame), Python's
    // zlib, bz2 and lzma, and two hand-constructed ADC and LZBITMAP members.
    static readonly (string Name,string Base64,int Bytes)[] Cases=[
        ("LZVN","6EFQRlMtUk8hOAjw//D/8P/wruNSTyEGAAAAAAAAAA==",1024),
        ("LZFSE","YnZ4MgAgAAAMAEAAAAUAcKkle9v4EAAwkAAAADy8QA/vAHAFXAEAAFcAAAAA8Bu8IL8BwG8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAD8JAADwkwAAAAAA3wPA9wAA8JN8D/wk3wMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAALXoHwAAAAAAAAAAwIv9f/+P/w9idngk",8192),
        ("Zlib","eJxzDHAL1g3yV3TEQQMAjGAIZQ==",32),
        ("LZBITMAP","WkJNCSoAACAAABcAABcAABcAAEFQRlMtUk8hQ0T/AAAAAAAAAAAAAAAAAAAAAAYAAAAAAA==",32),
        ("ADC","h0FQRlMtUk8hVAAH",32),
        ("Bzip2","QlpoOTFBWSZTWbM8WssAAAWWACACIQDYACAAMQwICqgbKeKcIUhCnxdyRThQkLM8Wss=",32),
        ("XZ","/Td6WFoAAATm1rRGAgAhARYAAAB0L+Wj4AAfAA9dACCUBM++v58mzlHqS9UAAAAAAigv5EtV74YAASsgimiYbR+2830BAAAAAARZWg==",32)
    ];

    internal static IReadOnlyList<DecoderStatus> Run(CancellationToken cancel)
    {
        var results=new List<DecoderStatus>();
        foreach(var (name,test,size) in Cases)
        {
            cancel.ThrowIfCancellationRequested();
            string? issue=null;
            try
            {
                if(name is "LZVN" or "LZFSE" or "Bzip2" or "XZ" && !NativeDecoder.Available)
                    throw new InvalidDataException("随附组件缺失、版本不符或无法加载。");
                var input=Convert.FromBase64String(test);
                byte[] decoded=name switch
                {
                    "LZVN"=>Compression.Decode(7,input,size),
                    "LZFSE"=>Compression.Decode(11,input,size),
                    "Zlib"=>Compression.Decode(3,input,size),
                    "LZBITMAP"=>Compression.Decode(13,input,size),
                    "ADC"=>ImageDecoding.Adc(input,size),
                    "Bzip2"=>NativeDecoder.Decode(input,size,EncodingKind.Bzip2),
                    "XZ"=>NativeDecoder.Decode(input,size,EncodingKind.Xz),
                    _=>throw new InvalidOperationException("未知解码项目。")
                };
                ReadOnlySpan<byte> unit="APFS-RO!"u8;
                if(decoded.Length!=size || size%unit.Length!=0)issue="还原长度不符。";
                else for(int i=0;i<decoded.Length;i+=unit.Length)
                    if(!decoded.AsSpan(i,unit.Length).SequenceEqual(unit)){issue="还原内容不符。";break;}
            }
            catch(Exception e)when(e is IOException or InvalidDataException or NotSupportedException){issue=e.Message;}
            results.Add(new(name,issue==null,issue));
        }
        return results.AsReadOnly();
    }
}

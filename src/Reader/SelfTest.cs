using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
namespace Apfs.Reader;

public sealed record Installation(string Version,string Runtime,string? WinFsp,string? BridgeError,int Files,long Bytes,
    string ContentFingerprint,IReadOnlyList<DecoderStatus> Decoders)
{
    public bool Codec=>Decoders.Count==7 && Decoders.All(test=>test.Passed);
    public bool Passed=>Codec && BridgeError==null && Files==11;
}

public sealed partial class Session
{
    public static string DemoPath=>Path.Combine(AppContext.BaseDirectory,"Demo.apfs");
    public static Session Demo(CancellationToken cancel=default)
    {
        const string Example="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
        var src=new ImageSource(DemoPath);
        try
        {
            cancel.ThrowIfCancellationRequested();
            if(src.Length!=4194304)throw new InvalidDataException("随附示例卷的长度不符合预期。");
            var data=new byte[4194304];
            src.Read(0,data);
            if(Convert.ToHexString(SHA256.HashData(data))!=Example)
                throw new InvalidDataException("示例卷与此版本不匹配。请重新解压完整程序包。");
            return new Session(src,"内置示例",DemoPath);
        }
        catch{src.Dispose();throw;}
    }

    /// The self-check requires neither a real disk nor administrative access.
    public static Installation SelfTest(CancellationToken cancel=default)
    {
        using var sample=Demo(cancel);
        var selection=sample.Inspect(sample.Layout.Single(),cancel:cancel);
        var c=sample.Read(selection.Selection.Volumes.Single(),cancel:cancel);
        if(c.NeedsAttention || c.Stats.ReadableFiles!=11 || c.Volume.Xid!=20)
            throw new InvalidDataException("示例卷的文件目录与本版本不一致。");
        if(sample.CheckSpace(cancel) is not {Consistent:true,Chunks:1,Maps:1,ComparedStreams:9})
            throw new InvalidDataException("示例卷的空间检查结果与本版本不一致。");
        int files=0;
        long bytes=0;
        using var fingerprint=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> sizeAndId=stackalloc byte[16];
        foreach(var file in c.Root.Descendants().Where(x=>x.Readable).OrderBy(x=>x.ObjectId))
        {
            string first=c.ComputeHash(file,cancel);
            if(!c.ConfirmReads(first,c.ComputeHash(file,cancel)))throw new IOException(c.Failure);
            BinaryPrimitives.WriteUInt64LittleEndian(sizeAndId,file.ObjectId);
            BinaryPrimitives.WriteInt64LittleEndian(sizeAndId[8..],file.Length);
            fingerprint.AppendData(sizeAndId);
            fingerprint.AppendData(Convert.FromHexString(first));
            files++;
            bytes=checked(bytes+file.Length);
        }
        string actual=Convert.ToHexStringLower(fingerprint.GetHashAndReset());
        if(actual!="1fcb61514cd5acff6275911f7c0e245cacfbbf7dddcf0ca8c6559b3300a75f02")
            throw new InvalidDataException("从示例卷取出的文件内容与已知原文不符。");
        string? error=null;
        try{PartitionSource.VerifyInstallation();}
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){error=ex.Message;}
        return new(typeof(Session).Assembly.GetName().Version!.ToString(3),
            RuntimeInformation.FrameworkDescription,MountRuntime.Version,error,files,bytes,actual,CodecTests.Run(cancel));
    }
}

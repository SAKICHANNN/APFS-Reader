using Apfs.Mount;
using System.Security.Cryptography;
using System.Text;

namespace Apfs.Reader;

/// <summary>
/// A deliberately path-free record of the expected contents of an image
/// workspace. Retain it independently. Its checksum catches copying errors
/// but does not prove who supplied the record or that it is the latest one.
/// </summary>
public sealed class ImageWorkspaceReceipt
{
    const string Header="APFS Reader image workspace check v1\r\nWorkspaceSHA256=";
    internal const int Length=192;
    public string WorkspaceSha256 {get;}

    static InvalidDataException Invalid()=>new(MountRuntime.EnglishLabels?
        "This workspace check is incomplete or has changed. Choose the original .apfscheck file.":
        "工作区核对记录不完整或已改变。请选择原先保留的 .apfscheck 文件。");

    ImageWorkspaceReceipt(string digest)
    {
        if(digest is not {Length:64} || !digest.All(char.IsAsciiHexDigit) || digest.All(c=>c=='0'))
            throw Invalid();
        WorkspaceSha256=digest.ToUpperInvariant();
    }

    /// <summary>Capture only a complete, clean image workspace disconnect.</summary>
    public static ImageWorkspaceReceipt Capture(DriveStatus ended)
    {
        ArgumentNullException.ThrowIfNull(ended);
        if(!NativeImages.HasImageWorkspaceReceipt(ended) ||
            ended.NativeTargetName!=null && ended.NativeExistingSha256==null ||
            ended.Errors!=0 || ended.NeedsAttention)
            throw new InvalidOperationException(MountRuntime.EnglishLabels?
                "Disconnect the editable image safely before saving its workspace check.":
                "请先安全断开可编辑镜像，再保存工作区核对记录。");
        return new(ended.WorkspaceSha256!);
    }

    internal byte[] Encode()
    {
        string body=Header+WorkspaceSha256+"\r\n";
        string check=Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(body)));
        return Encoding.ASCII.GetBytes(body+"Check="+check+"\r\n");
    }

    internal static ImageWorkspaceReceipt Decode(ReadOnlySpan<byte> data)
    {
        if(data.Length!=Length)throw Invalid();
        var result=new ImageWorkspaceReceipt(Encoding.ASCII.GetString(data.Slice(Header.Length,64)));
        if(!data.SequenceEqual(result.Encode()))throw Invalid();
        return result;
    }

    public void SaveNew(string path,CancellationToken cancel=default)=>
        WorkspaceFileGuard.SaveImageCheck(path,this,cancel);

    public static ImageWorkspaceReceipt Load(string path,CancellationToken cancel=default)=>
        WorkspaceFileGuard.LoadImageCheck(path,cancel);
}

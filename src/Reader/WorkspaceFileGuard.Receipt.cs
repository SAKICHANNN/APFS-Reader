using Apfs.Core;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Reader;

internal sealed partial class WorkspaceFileGuard
{
    enum ReceiptKind { Image,Device,Workspace }
    const string ReceiptSuffix=".apfsreceipt",DeviceReceiptSuffix=".apfsdevice";
    static string Suffix(ReceiptKind kind)=>kind switch
    {
        ReceiptKind.Image=>ReceiptSuffix,
        ReceiptKind.Device=>DeviceReceiptSuffix,
        ReceiptKind.Workspace=>".apfscheck",
        _=>throw new InvalidOperationException("无法确定凭证类型。")
    };

    internal static DeviceWorkspaceReceipt LoadDeviceReceipt(string path,CancellationToken cancel)=>
        DeviceWorkspaceReceipt.Decode(ReadReceipt(path,ReceiptKind.Device,cancel));

    internal static ImageWorkspaceReceipt LoadImageCheck(string path,CancellationToken cancel)=>
        ImageWorkspaceReceipt.Decode(ReadReceipt(path,ReceiptKind.Workspace,cancel));

    internal static NativeVolumeReceipt LoadReceipt(string path,CancellationToken cancel)=>
        NativeVolumeReceipt.Decode(ReadReceipt(path,ReceiptKind.Image,cancel));

    static byte[] ReadReceipt(string path,ReceiptKind kind,CancellationToken cancel,FileKey? folder=null)
    {
        cancel.ThrowIfCancellationRequested();
        using var file=new WorkspaceFileGuard(path,false,inspect:true,receiptKind:kind,receiptFolder:folder);
        long size=file.Stream.Length;
        if(size is <=0 or >NativeVolumeReceipt.Limit || kind==ReceiptKind.Device && size!=DeviceWorkspaceReceipt.Length ||
            kind==ReceiptKind.Workspace && size!=ImageWorkspaceReceipt.Length)
            throw new InvalidDataException("凭证文件大小不符。请重新选择上次保存的凭证。");
        byte[] data=new byte[checked((int)size)];
        file.Stream.ReadExactly(data);
        if(file.Stream.ReadByte()!=-1)throw new InvalidDataException("回执末尾有多余数据。");
        cancel.ThrowIfCancellationRequested();
        return data;
    }

    internal static FileKey HoldReceiptFolder(string directory,List<SafeFileHandle> held)
    {
        // A fixed leaf is used only to validate the directory components.
        // Open no probe files and do not create the directory.
        string leaf=Path.Join(directory,"APFS.apfsreceipt");
        PinParents(leaf,Components(leaf,ReceiptSuffix),held);
        var parent=held[^1];
        CheckImageParent(parent);
        var key=WindowsInput.Stamp(parent,true).Key;
        using var access=Relative(parent,"",Mode.Destination);
        if(WindowsInput.Stamp(access,true).Key!=key)throw new IOException("凭证目录身份已变化。");
        return key;
    }

    internal static void SaveReceipt(string path,NativeVolumeReceipt receipt,CancellationToken cancel,FileKey? folder=null)=>
        SaveBytes(path,receipt.Encode(),ReceiptKind.Image,cancel,folder);

    internal static void SaveDeviceReceipt(string path,DeviceWorkspaceReceipt receipt,CancellationToken cancel,FileKey? folder=null)=>
        SaveBytes(path,System.Text.Encoding.ASCII.GetBytes(receipt.Encode()),ReceiptKind.Device,cancel,folder);

    internal static void SaveImageCheck(string path,ImageWorkspaceReceipt receipt,CancellationToken cancel,FileKey? folder=null)=>
        SaveBytes(path,receipt.Encode(),ReceiptKind.Workspace,cancel,folder);

    static void SaveBytes(string path,byte[] data,ReceiptKind kind,CancellationToken cancel,FileKey? folder)
    {
        cancel.ThrowIfCancellationRequested();
        using var file=new WorkspaceFileGuard(path,true,data.Length,receiptKind:kind,receiptFolder:folder);
        file.Stream.Write(data);
        file.Stream.Flush(true);
        file.VerifyStage();
        file.Stream.Position=0;
        byte[] readback=new byte[data.Length];
        file.Stream.ReadExactly(readback);
        if(!data.AsSpan().SequenceEqual(readback) || file.Stream.ReadByte()!=-1)
            throw new IOException("凭证回读不符，请勿使用 .partial 临时文件。");
        switch(kind)
        {
            case ReceiptKind.Device:_=DeviceWorkspaceReceipt.Decode(readback);break;
            case ReceiptKind.Image:_=NativeVolumeReceipt.Decode(readback);break;
            case ReceiptKind.Workspace:_=ImageWorkspaceReceipt.Decode(readback);break;
            default:throw new InvalidOperationException();
        }
        // This is the same no-replace, pinned-parent commit used for images.
        file.RenameStage(cancel);
    }
}

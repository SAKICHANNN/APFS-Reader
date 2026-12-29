using Apfs.Core;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Reader;

/// <summary>Save individual, already issued receipts to one chosen local folder.
/// Each result is independently committed. A later failure never rolls back or
/// replaces a previous file. Keep this object open for the whole batch.</summary>
public sealed class ReceiptFolder:IDisposable
{
    readonly string directory;
    readonly List<SafeFileHandle> parents=[];
    readonly FileKey identity;
    readonly Lock gate=new();

    public ReceiptFolder(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if(directory.Length<3 || !char.IsAsciiLetter(directory[0]) || directory[1]!=':' || directory[2]!='\\')
            throw new ArgumentException("请选择本机上的完整文件夹路径。");
        this.directory=directory;
        try{identity=WorkspaceFileGuard.HoldReceiptFolder(directory,parents);}
        catch{Dispose();throw;}
    }

    void Write(string name,object receipt,CancellationToken cancel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        // Require one literal component. Absolute paths, drive-relative names,
        // child folders and alternate data streams cannot override the folder.
        if(name.AsSpan().ContainsAny('\\','/',':'))throw new ArgumentException("请选择单独的凭证文件名。");
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(parents.Count==0,this);
            cancel.ThrowIfCancellationRequested();
            string path=Path.Join(directory,name);
            switch(receipt)
            {
                case NativeVolumeReceipt volume:WorkspaceFileGuard.SaveReceipt(path,volume,cancel,identity);break;
                case DeviceWorkspaceReceipt device:WorkspaceFileGuard.SaveDeviceReceipt(path,device,cancel,identity);break;
                case ImageWorkspaceReceipt image:WorkspaceFileGuard.SaveImageCheck(path,image,cancel,identity);break;
                default:throw new InvalidOperationException();
            }
        }
    }

    public void SaveNew(string name,NativeVolumeReceipt receipt,CancellationToken cancel=default)=>
        Write(name,receipt??throw new ArgumentNullException(nameof(receipt)),cancel);

    public void SaveNew(string name,DeviceWorkspaceReceipt receipt,CancellationToken cancel=default)=>
        Write(name,receipt??throw new ArgumentNullException(nameof(receipt)),cancel);

    public void SaveNew(string name,ImageWorkspaceReceipt receipt,CancellationToken cancel=default)=>
        Write(name,receipt??throw new ArgumentNullException(nameof(receipt)),cancel);

    public void Dispose()
    {
        lock(gate)
        {
            for(int i=parents.Count-1;i>=0;i--)parents[i].Dispose();
            parents.Clear();
        }
    }
}

using Apfs.Core;
using Apfs.Export;
namespace Apfs.Reader;

public sealed partial class Session
{
    public SavedIndex SaveIndex(string destination,IProgress<ScanProgress>? progress=null,CancellationToken cancel=default)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            cancel.ThrowIfCancellationRequested();
            CheckPhysical();
            if(Failed || Active==null || Catalog==null)throw new InvalidOperationException("请先打开可用的 APFS 目录。");
            return DirectoryIndex.Save(Catalog,Active.Container.Uuid,Device?.DiskNumber,
                ImageInfo?.Format??SparseInfo?.Format,SparseInfo?.ZeroBytes,destination,progress,cancel);
        }
    }
}

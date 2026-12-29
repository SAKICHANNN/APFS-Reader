using Apfs.Core;
using Apfs.Device;

namespace Apfs.Reader;

public sealed partial class Session
{
    // Pure spelling and digest checks, before discovery or a UAC prompt.
    public static void ValidatePartitionIndexRequest(Guid volume,string path,string? expectedPartition=null)
    {
        if(volume==Guid.Empty)throw new ArgumentException("请明确指定 APFS 卷 UUID。",nameof(volume));
        if(expectedPartition!=null)IndexedPartition.ValidatePin(expectedPartition);
        try{WorkspaceFileGuard.CheckIndexPath(path);}
        catch(IOException error){throw new ArgumentException(error.Message,nameof(path),error);}
    }

    /// <summary>Read the complete physical partition twice and create a new
    /// independent index. Close this session and confirm HelperExit before
    /// accepting the receipt. Keep the index digest separately.</summary>
    public PartitionIndexReceipt CapturePartitionIndex(Guid volume,string path,string? expectedPartition=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        ValidatePartitionIndexRequest(volume,path,expectedPartition);
        return CreatePartitionIndex(volume,path,expectedPartition,()=>Discovery.Inspect(cancel),cancel,progress);
    }
}

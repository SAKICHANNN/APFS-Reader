using Apfs.Core;
using Apfs.Device;

namespace Apfs.Reader;

/// <summary>Evidence from two matching full reads. Keep IndexSha256 independently
/// from the index file. This is a consistency check, not a media health test.</summary>
public sealed record PartitionIndexReceipt(long PartitionBytes,long IndexBytes,string PartitionSha256,
    string IndexSha256,string BindingSha256,Guid ContainerId,ulong Checkpoint,Guid VolumeId,ulong VolumeXid);

// The device and its exit acknowledgement belong to Session. This lease owns
// only the read-only slice, index handle and authenticated view above it.
internal sealed class IndexedPartition:IDisposable
{
    readonly PartitionIndexFile index;
    readonly ISource borrowed;
    readonly Func<DiscoveryReport> inventory;
    int disposed;
    internal PhysicalSourceBinding Binding {get;}
    internal VerifiedSlice Source {get;}
    internal WorkspaceFileGuard.SourceExclusion Exclusion {get;}

    static void Current(ISource part)
    {
        if(part is not ISourceInterruption interrupted)
            throw new IOException("缺少设备断开状态，已停止使用分区索引。");
        if(interrupted.InterruptionReason is {} reason)throw new IOException(reason);
    }

    static WorkspaceFileGuard.SourceExclusion Exclude(PhysicalSourceBinding binding,ISource part,
        Func<DiscoveryReport> inventory)=>binding.Exclude(()=>
    {
        Current(part);
        var report=inventory();
        Current(part);
        return report;
    });

    internal static PartitionIndexReceipt Create(Target device,Guid volume,ISource part,string path,
        string? expected,Func<DiscoveryReport> inventory,CancellationToken cancel,IProgress<ScanProgress>? progress,
        DeviceVolume? selected=null)
    {
        cancel.ThrowIfCancellationRequested();
        Current(part);
        WorkspaceFileGuard.CheckIndexPath(path);
        if(expected!=null)ValidatePin(expected);
        _=PartitionIndexFile.ExpectedBytes(device.Size);
        var binding=PhysicalSourceBinding.Capture(device,inventory(),part,volume,cancel);
        selected?.Check(binding);
        var exclusion=Exclude(binding,part,inventory);
        using var file=WorkspaceFileGuard.StageIndexAwayFrom(path,device.Size,exclusion);
        using var view=VerifiedSlice.OpenIndexed(part,device.Size,file.Stream,binding.Fingerprint,expected,cancel,progress);
        binding.Revalidate(inventory(),view,cancel);
        string pin=view.IndexSha256??throw new IOException("缺少已核对的分区索引摘要。");
        var receipt=new PartitionIndexReceipt(view.Length,file.Length,view.Sha256,pin,binding.Fingerprint,
            binding.ContainerId,binding.CheckpointXid,binding.VolumeId,binding.VolumeXid);
        // No public name before both full passes, checkpoint revalidation,
        // stable storage, authenticated file readback and a final disk check.
        progress?.Report(new("正在重新核对完整索引并保存",0,file.Length){PartitionStage=PartitionScanStage.SaveIndex});
        Current(view);
        file.Publish(pin,cancel);
        Current(view);
        return receipt;
    }

    internal static void ValidatePin(string sha)
    {
        if(sha is not {Length:64} || !sha.All(char.IsAsciiHexDigit) || sha.All(c=>c=='0'))
            throw new ArgumentException("请提供独立保留的完整 SHA-256 摘要。");
    }

    internal static IndexedPartition Open(Target device,Guid volume,ISource part,string path,string pin,
        Func<DiscoveryReport> inventory,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        cancel.ThrowIfCancellationRequested();
        ValidatePin(pin);
        _=PartitionIndexFile.ExpectedBytes(device.Size);
        WorkspaceFileGuard.CheckIndexPath(path);
        Current(part);
        var binding=PhysicalSourceBinding.Capture(device,inventory(),part,volume,cancel);
        var exclusion=Exclude(binding,part,inventory);
        var file=WorkspaceFileGuard.OpenIndexAwayFrom(path,device.Size,exclusion);
        try
        {
            var view=VerifiedSlice.Restore(part,device.Size,file.Stream,binding.Fingerprint,pin,null,cancel,progress);
            try
            {
                binding.Revalidate(inventory(),view,cancel);
                Current(view);
                return new(binding,part,file,view,inventory);
            }
            catch{view.Dispose();throw;}
        }
        catch{file.Dispose();throw;}
    }

    IndexedPartition(PhysicalSourceBinding binding,ISource part,PartitionIndexFile index,VerifiedSlice view,
        Func<DiscoveryReport> inventory)
    {
        this.index=index;
        this.inventory=inventory;
        borrowed=part;
        Binding=binding;
        Source=view;
        Exclusion=Exclude(binding,view,inventory);
    }

    internal void Revalidate(CancellationToken cancel=default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed)!=0,this);
        try
        {
            Current(Source);
            Binding.Revalidate(inventory(),Source,cancel);
            Current(Source);
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){throw;}
        catch(Exception ex){Source.Invalidate(ex);throw;}
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0)return;
        Source.Dispose();
        try{index.Dispose();}
        finally{borrowed.Dispose();}
    }
}

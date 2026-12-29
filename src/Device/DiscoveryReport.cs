namespace Apfs.Device;

public enum DiscoverySkipReason
{
    DiskSystem, DiskBoot, DiskClustered, DiskOffline, DiskNotGpt, DiskIdMissing,
    DiskStateUnknown, DiskNotFound, DiskNumberMissing, PartitionSystem, PartitionBoot,
    PartitionIdMissing, PartitionStateUnknown
}

// Never retain a provider object, path, model or device identifier for a skipped partition.
public sealed record SkippedPartition(int? DiskNumber,int? PartitionNumber,DiscoverySkipReason Reason)
{
    public string Location=>(DiskNumber is int d?$"磁盘 {d}":"磁盘编号未知")+
        (PartitionNumber is int p?$"  ·  分区 {p}":"  ·  分区编号未知");
    public string Description=>Reason switch
    {
        DiscoverySkipReason.DiskSystem=>"磁盘包含 Windows 系统分区",
        DiscoverySkipReason.DiskBoot=>"磁盘包含 Windows 引导分区",
        DiscoverySkipReason.DiskClustered=>"磁盘由群集管理",
        DiscoverySkipReason.DiskOffline=>"磁盘处于脱机状态",
        DiscoverySkipReason.DiskNotGpt=>"磁盘使用非 GPT 分区表",
        DiscoverySkipReason.DiskIdMissing=>"无法确认磁盘的 GPT 标识",
        DiscoverySkipReason.DiskStateUnknown=>"无法确认磁盘状态",
        DiscoverySkipReason.DiskNotFound=>"Windows 清单中缺少对应的磁盘记录",
        DiscoverySkipReason.DiskNumberMissing=>"分区缺少有效的磁盘编号",
        DiscoverySkipReason.PartitionSystem=>"Windows 系统分区",
        DiscoverySkipReason.PartitionBoot=>"Windows 引导分区",
        DiscoverySkipReason.PartitionIdMissing=>"无法确认分区的 GPT 标识",
        DiscoverySkipReason.PartitionStateUnknown=>"无法确认分区状态",
        _=>"无法确认分区信息"
    };
}

/// One Windows inventory snapshot. Targets still require identity and ambiguity checks before use.
public sealed class DiscoveryReport
{
    public IReadOnlyList<Target> Targets {get;}
    public IReadOnlyList<SkippedPartition> Skipped {get;}

    internal DiscoveryReport(IEnumerable<Target> targets,IEnumerable<SkippedPartition> skipped)
    {
        Targets=targets.OrderBy(x=>x.DiskNumber).ThenBy(x=>x.PartitionNumber).ToList().AsReadOnly();
        Skipped=skipped.OrderBy(x=>x.DiskNumber).ThenBy(x=>x.PartitionNumber).ToList().AsReadOnly();
    }
}

using Apfs.Core;
using Apfs.Device;

namespace Apfs.Reader;

public sealed partial class Session
{
    IndexedPartition? indexed;
    bool preparingIndex;
    internal bool HasPartitionIndex=>indexed!=null;

    PartitionSource RequireFreshPhysical()
    {
        EnsureCanChange();
        if(source is not PartitionSource live || Layout is not [var part] || part.Start!=0 ||
            part.Id!=live.Device.PartitionId || part.Length!=live.Length || part.SectorSize!=live.Device.Sector ||
            indexed!=null || Active!=null || Catalog!=null || guards.Count!=0 || footprints.Count!=0)
            throw new InvalidOperationException("请使用单独打开、尚未读取目录的只读物理分区会话。");
        return live;
    }

    internal PartitionIndexReceipt CreatePartitionIndex(Guid volume,string path,string? expected,
        Func<DiscoveryReport> inventory,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null,
        DeviceVolume? selected=null)
    {
        lock(gate)
        {
            cancel.ThrowIfCancellationRequested();
            var live=RequireFreshPhysical();
            preparingIndex=true;
            try
            {
                using var part=OpenPartition(Layout[0]);
                return IndexedPartition.Create(live.Device,volume,part,path,expected,inventory,cancel,progress,selected);
            }
            finally{preparingIndex=false;}
        }
    }

    internal IndexedPartition RestorePartitionIndex(Guid volume,string path,string expectedIndex,
        Func<DiscoveryReport> inventory,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        lock(gate)
        {
            cancel.ThrowIfCancellationRequested();
            var live=RequireFreshPhysical();
            preparingIndex=true;
            try
            {
                var part=OpenPartition(Layout[0]);
                IndexedPartition lease;
                try{lease=IndexedPartition.Open(live.Device,volume,part,path,expectedIndex,inventory,cancel,progress);}
                catch{part.Dispose();throw;}
                try
                {
                    ObjectDisposedException.ThrowIf(disposed,this);
                    CheckPhysical();
                    cancel.ThrowIfCancellationRequested();
                    return indexed=lease;
                }
                catch{lease.Dispose();throw;}
            }
            finally{preparingIndex=false;}
        }
    }

    void CheckIndexedSelection(View view,VolumeHeader volume,Snapshot? history)
    {
        if(indexed is not {} lease)return;
        var identity=lease.Binding;
        if(history!=null || !view.Container.Uses(lease.Source) || view.Selection.Historical || view.Container.Uuid!=identity.ContainerId ||
            view.Container.Latest.Xid!=identity.CheckpointXid || view.Selection.Checkpoint.Xid!=identity.CheckpointXid ||
            volume.Uuid!=identity.VolumeId || volume.Xid!=identity.VolumeXid ||
            !ReferenceEquals(view.Partition,Layout.Single()) ||
            !ReferenceEquals(RequireSameVolume(view.Selection.Volumes,volume),volume))
            throw new InvalidDataException("索引只绑定本次核对过的分区、容器、最新检查点和指定卷。");
    }
}

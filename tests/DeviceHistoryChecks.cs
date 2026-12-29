using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    const string EarlierName=@"\Draft.bin",LastName=@"\Edited.bin";
    static DeviceHistoryRequest BuildDeviceHistory(Session session,IndexedPartition lease,DeviceVolume volume,
        string index,string expectedIndex,string path,byte[] data,List<int> ends)
    {
        var target=lease.Binding.Selected;
        var request=volume.Attach(target,'T',index,expectedIndex,path,true);
        var journal=DeviceJournal.Open(session,lease,request);
        using(journal.Pin)
        using(journal.Log)
        {
            var start=new DriveStatus
            {
                SessionId=Guid.NewGuid(),Letter='T',HostPid=112,StartedUtc=DateTimeOffset.UtcNow,
                SourceKind="device",SourceName=target.ToString(),ContainerId=volume.ContainerId,
                VolumeId=volume.VolumeId,VolumeName=volume.Name,Checkpoint=volume.Checkpoint,
                VolumeXid=volume.VolumeXid,Partition=1,Capacity=target.Size,VolumeSerialNumber=29,
                ReadOnly=false,WorkspaceName=Path.GetFileName(path),DeviceWorkspace=journal.Proof,
                WorkspaceBytes=journal.Log.FileBytes,WorkspaceGeneration=journal.Log.Generation,
                WorkspaceFreeBytes=journal.Pin.AvailableBytes()
            };
            Require(DeviceWorkspace.Ready(request,start),"history fixture from a bound journal");
            var tree=new WorkspaceTree(session.Catalog!,journal.Log,journal.Pin.AvailableBytes);
            void Record()=>ends.Add(checked((int)journal.Log.FileBytes));
            Record();
            var node=tree.Create(EarlierName,false,WorkspaceTree.Normal);Record();
            tree.Write(node,0,data);Record();
            tree.Rename(node,LastName,false);Record();
            tree.Delete(node);Record();
            var end=start.SampleWorkspace(new MountCounters(),journal.Log,tree.FreeBytes,true);
            journal.VerifyFinal(start,end);
            return new(volume,DeviceWorkspaceReceipt.Capture(end),index,path);
        }
    }
}

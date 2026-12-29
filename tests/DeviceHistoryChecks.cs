using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    const string EarlierName=@"\Draft.bin",LastName=@"\Edited.bin";
    static void ReadSavedDeviceHistory(DeviceHistoryRequest request,string restored,WorkspaceVersion exact,
        byte[] expected,byte[] image,Target device)
    {
        using var power=DevicePower.ForCheck(out _);
        using var channel=new SessionChannel(image);
        using var raw=PartitionSource.ForPowerCheck(channel,device,power);
        using var session=Session.FinishPhysical(raw);
        var lease=session.RestorePartitionIndex(request.Volume.VolumeId,request.PartitionIndex,request.Receipt.IndexSha256,
            ()=>new([device],[]));
        var view=session.Inspect(session.Layout.Single());
        var catalog=session.Read(view.Selection.Volumes.Single());
        Require(session.CheckSpace().Consistent,"reopen against the original partition");
        var stale=request.Receipt.Reopen(device,request.Volume.VolumeId,'T',request.PartitionIndex,restored);
        Reject<InvalidDataException>(()=>DeviceJournal.Open(session,lease,stale),"old receipt cannot open an earlier copy");
        var choice=request.Volume.Attach(device,'T',request.PartitionIndex,request.Receipt.IndexSha256,restored,
            false,exact.TargetSha256);
        var copy=DeviceJournal.Open(session,lease,choice);
        using(copy.Pin)
        using(copy.Log)
        {
            var tree=new WorkspaceTree(catalog,copy.Log,copy.Pin.AvailableBytes);
            var file=tree.Find(EarlierName)!;
            var bytes=new byte[expected.Length];
            Require(copy.Log.Generation==exact.Generation && file.Length==bytes.Length &&
                tree.Read(file,0,bytes)==bytes.Length && bytes.SequenceEqual(expected) && tree.Find(LastName)==null,
                "restored name and full payload through the normal device journal");
            copy.Revalidate();
        }
    }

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

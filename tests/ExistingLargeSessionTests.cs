using Apfs.Mount;
using Apfs.Reader;
using System.Runtime.InteropServices;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class WorkspaceCalls
    {
        // Use the production request, worker, callbacks and detach receipt.
        // The serialized letter is only data. No host, device or pipe starts.
        static DriveStatus EditLarge(string path,string output,string digest,long bytes,byte[] patch,byte[] note)
        {
            var plan=NativeVolumes.PreviewCopy(path,output,digest);
            string journal=plan.Workspace;
            Require(plan.UsesSparseStorage && plan.SeedBytes>=Allocated(path) && plan.SeedBytes<256L*MiB &&
                plan.ImageBytes==bytes && plan.MinimumFreeBytes<bytes && plan.MinimumFreeBytes>plan.SeedBytes &&
                plan.EditBytes is >0 and <=(128L<<20) && !File.Exists(output) && !File.Exists(journal),
                "preview accounts for nonzero bands without creating files");
            Console.WriteLine($"STEP  Budget {plan.SeedBytes} {plan.MinimumFreeBytes} {plan.EditBytes}");
            var request=Wire(new("open",Request:plan.Request('q'))).Request!.Validate(true);
            Require(request.NativeExistingBytes==bytes && request.NativeBaseSha256==digest,"wire size and digest");
            using var host=Session.Image(path);
            var (_,view,volume)=request.SelectVolume(host,default);
            var catalog=host.Read(volume);
            Require(catalog.Capacity==bytes && host.CheckSpace().Consistent,"selected allocation");
            var initial=new DriveStatus
            {
                SessionId=Guid.NewGuid(),HostPid=Environment.ProcessId,Letter='Q',StartedUtc=DateTimeOffset.UtcNow,
                SourceKind="image",SourceName=Path.GetFileName(path),VolumeName=volume.Name,
                ContainerId=view.Container.Uuid,VolumeId=volume.Uuid,VolumeSerialNumber=123,VolumeXid=volume.Xid,
                Checkpoint=view.Selection.Checkpoint.Xid,Partition=1,Capacity=bytes,ReadOnly=false,
                WorkspaceName=Path.GetFileName(journal)
            };
            var completed=new List<NativePreparationStep>();
            void Progress(string line)
            {
                Require(NativeVolumes.TryReadPreparation(line,out var step,out int percent),"preparation report");
                if(percent!=100)return;
                completed.Add(step);
                Console.WriteLine($"STEP  {step}");
            }
            var (pin,log,tree,image)=NativeVolumes.PrepareExisting(request,host,default,new(Progress));
            using(pin)
            using(log)
            using(image)
            {
                Require(completed.SequenceEqual(new[]{NativePreparationStep.CheckingSource,
                    NativePreparationStep.CheckingWorkspace,NativePreparationStep.WritingImage,
                    NativePreparationStep.ReadingImage,NativePreparationStep.ComparingImage}),"complete seed");
                var counters=new MountCounters();
                var fs=new WorkspaceFileSystem(tree,123,counters,counters.Fail,pending:true,publish:image.Flush);
                DriveStatus Sample(bool closed=false)=>Wire(new("state",Status:NativeVolumes.Describe(
                    initial.SampleWorkspace(counters,log,tree.ReportedFreeBytes,closed),image,tree,closed))).Status!;
                var ready=Sample();
                Require(NativeVolumes.Ready(request,ready) && ready.NativeExistingSha256==digest &&
                    ready.NativeXid==4 && ready.NativeFreeBytes==plan.EditBytes && !File.Exists(output) &&
                    DriveController.FinalWait(ready)==TimeSpan.FromMinutes(bytes==16L<<30?60:15),
                    "pending sparse copy, edit budget and deadline");
                fs.Activate();
                void Put(object node,object handle,byte[] data,ulong at)
                {
                    var memory=GCHandle.Alloc(data,GCHandleType.Pinned);
                    try
                    {
                        Require(fs.Write(node,handle,memory.AddrOfPinnedObject(),at,(uint)data.Length,
                            false,false,out uint written,out _)==0 && written==data.Length,"complete callback");
                    }
                    finally{memory.Free();}
                }

                Require(fs.Open(@"\source.bin",0,Edit,out var n,out var h,out _,out _)==0,"original handle");
                Put(n,h,patch,65535);
                Require(!fs.Drain() && image.State.Xid==4 && !File.Exists(output),"busy close");
                Require(fs.Flush(n,h,out _)==0 && image.State.Xid==5 &&
                    fs.Flush(null!,null!,out _)==0 && image.State.Xid==5,"one changed checkpoint");
                fs.Cleanup(n,h,@"\source.bin",0);
                fs.Close(n,h);
                Console.WriteLine("STEP  Flushed");
                Require(fs.Create(@"\note",0,Edit,HintsForNote,[],0,out n,out h,out _,out _)==0,"new handle");
                Put(n,h,note,0);
                fs.Cleanup(n,h,@"\note",0);
                fs.Close(n,h);
                var pending=Sample();
                Require(DriveController.SameDrive(ready,pending) && pending.NativeXid==5 &&
                    pending.NativeGeneration<pending.WorkspaceGeneration && !File.Exists(output) &&
                    !NativeVolumes.HasPublicationReceipt(pending),"late changes pending");
                Require(fs.Drain(),"detach with pending data");
                var end=Sample(true);
                Require(DriveController.SameDrive(ready,end) && NativeVolumes.HasPublicationReceipt(end) &&
                    end.NativeXid==6 && end.NativeSha256!=digest && end.NativeExistingSha256==digest &&
                    end.NativeCapacityBytes==bytes && !File.Exists(output),"receipt before release");
                Console.WriteLine("STEP  Drained");
                image.Commit();
                return end;
            }
        }
    }
}

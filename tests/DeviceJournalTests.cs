using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static async Task DeviceJournalTests()
    {
        int before=count;
        const string hash="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
        string dir=PrivatePartitionFolder();
        byte[] image=File.ReadAllBytes(Path.Combine("artifacts","sample","DemoTimeline.apfs"));
        static string Sha(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        Require(Sha(image)==hash,"known demo");
        var target=MockDevice() with{PartitionNumber=7};
        var connected=target;
        DiscoveryReport Inventory()=>new([connected],[]);
        using var power=DevicePower.ForCheck(out _);
        using var pipe=new SessionChannel(image);
        using var raw=PartitionSource.ForPowerCheck(pipe,target,power);
        using var session=Session.FinishPhysical(raw);
        Guid volume=new Container(new BufferSource(image)).OpenBest().Volumes.Single().Uuid;
        string path=Path.Combine(dir,"test.apfsidx");
        var made=session.CreatePartitionIndex(volume,path,hash,Inventory);
        var messages=new List<(NativePreparationStep,int)>();
        Task Receive(string message)
        {
            if(!NativeVolumes.TryReadPreparation(message,out var step,out int percent))
                throw new Exception("unexpected device preparation message");
            messages.Add((step,percent));
            return Task.CompletedTask;
        }
        IndexedPartition? restored=null;
        await NativeVolumes.DuringPreparation(Receive,default,(meter,token)=>
            restored=session.RestorePartitionIndex(volume,path,made.IndexSha256,Inventory,token,meter.DeviceIndex()));
        var lease=restored!;
        Require(messages.SequenceEqual([(NativePreparationStep.CheckingPartitionIndex,0),
            (NativePreparationStep.CheckingPartitionIndex,100)]),"actual index table read");
        messages.Clear();
        var view=session.Inspect(session.Layout.Single());
        var catalog=session.Read(view.Selection.Volumes.Single());
        Require(session.CheckSpace().Consistent,"consistent demo");
        Reject<IOException>(()=>DriveRequest.FromSession(session),"no loss of indexed session during conversion");
        var request=new DriveRequest
        {
            Device=target with{HardwareToken=null},Volume=volume,PartitionIndex=path,ExpectedIndex=made.IndexSha256,
            Workspace=Path.Combine(dir,"work.apfswork"),CreateWorkspace=true,Letter='T'
        }.Validate(true);
        const string file=@"\local.bin";
        DriveStatus State(DeviceJournal binding)=>new()
        {
            SessionId=Guid.NewGuid(),Letter='T',HostPid=112,StartedUtc=DateTimeOffset.UtcNow,
            SourceKind="device",SourceName=target.ToString(),ContainerId=made.ContainerId,VolumeId=volume,
            Checkpoint=made.Checkpoint,VolumeXid=made.VolumeXid,VolumeName=catalog.Volume.Name,Partition=1,
            Capacity=view.Container.Capacity,VolumeSerialNumber=29,ReadOnly=false,WorkspaceName="work.apfswork",
            DeviceWorkspace=binding.Proof,WorkspaceBytes=binding.Log.FileBytes,WorkspaceGeneration=binding.Log.Generation,
            WorkspaceFreeBytes=binding.Pin.AvailableBytes()
        };
        string final;
        byte[] old;
        var created=await DeviceJournal.OpenAsync(session,lease,request,Receive,default);
        Require(messages.Count==0,"no replay progress while creating an empty journal");
        using(created.Pin)
        using(created.Log)
        {
            var start=State(created);
            Require(DeviceWorkspace.Ready(request,start) && start.DeviceWorkspace!.PartitionNumber==7,
                "non-first GPT partition with wire target");
            old=new byte[4096];
            created.Pin.Stream.Position=0;
            created.Pin.Stream.ReadExactly(old);
            Require(Sha(old)==created.Proof.OpeningWorkspaceSha256,"opening readback");
            var tree=new WorkspaceTree(catalog,created.Log,created.Pin.AvailableBytes);
            var node=tree.Create(file,false,WorkspaceTree.Normal);
            tree.Write(node,0,[5,6,7]);
            var end=start.SampleWorkspace(new MountCounters(),created.Log,tree.FreeBytes,true);
            final=end.WorkspaceSha256!;
            created.VerifyFinal(start,end);
            Require(end.WorkspaceGeneration==2 && final!=Sha(old),"two sealed changes");
            Reject<IOException>(()=>created.VerifyFinal(start,end with{WorkspaceSha256=null}),"missing fingerprint");
        }
        byte[] current=File.ReadAllBytes(request.Workspace!);
        Require(Sha(current)==final,"external hash of closed journal");
        var existing=request with{CreateWorkspace=false,ExpectedWorkspace=final};
        Reject<InvalidDataException>(()=>DeviceJournal.Open(session,lease,existing with{ExpectedWorkspace=Sha(old)}),
            "stale receipt for updated file");
        foreach(bool cancel in new[]{true,false})
        {
            using var stop=new CancellationTokenSource();
            var broken=new IOException("test report failure");
            async Task Lost(string message)
            {
                await Receive(message);
                if(messages.Last().Item2==100)
                {
                    if(cancel)stop.Cancel();
                    else throw broken;
                }
            }
            bool rejected=false;
            try{await DeviceJournal.OpenAsync(session,lease,existing,Lost,stop.Token);}
            catch(OperationCanceledException) when(cancel && stop.IsCancellationRequested){rejected=true;}
            catch(IOException e) when(!cancel && e==broken){rejected=true;}
            Require(rejected && Sha(File.ReadAllBytes(existing.Workspace!))==final &&
                messages.SequenceEqual([(NativePreparationStep.CheckingEdits,0),(NativePreparationStep.CheckingEdits,100)]),
                "last progress event cannot acquire a journal or retain its handle");
            messages.Clear();
        }
        var resumed=await DeviceJournal.OpenAsync(session,lease,existing,Receive,default);
        Require(messages.SequenceEqual([(NativePreparationStep.CheckingEdits,0),(NativePreparationStep.CheckingEdits,100)]),
            "journal read progress ends before a successful return");
        using(resumed.Pin)
        using(resumed.Log)
        {
            var start=State(resumed);
            var tree=new WorkspaceTree(catalog,resumed.Log,resumed.Pin.AvailableBytes);
            Require(DeviceWorkspace.Ready(existing,start) && tree.Find(file)?.Length==3,"replay known journal");
            resumed.VerifyFinal(start,start.SampleWorkspace(new MountCounters(),resumed.Log,tree.FreeBytes,true));
        }
        string Sample(string name,byte[] bytes)
        {
            string sample=Path.Combine(dir,name+".apfswork");
            using var stream=new FileStream(sample,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(bytes);
            return sample;
        }
        string reverted=Sample("reverted",old);
        Reject<InvalidDataException>(()=>DeviceJournal.Open(session,lease,existing with{Workspace=reverted}),
            "internally valid older journal cannot replace current one");
        Require(File.ReadAllBytes(reverted).AsSpan().SequenceEqual(old),"rejected prefix unchanged");
        byte[] extra=[..current,0x53];
        string torn=Sample("tail",extra);
        Reject<InvalidDataException>(()=>DeviceJournal.Open(session,lease,existing with{Workspace=torn,ExpectedWorkspace=Sha(extra)}),
            "even a separately hashed unsealed tail is refused");
        Require(File.ReadAllBytes(torn).AsSpan().SequenceEqual(extra),"tail left unchanged");

        // A write that returned successfully but no longer matches the bytes
        // read back must not be reported as a clean release.
        var tampered=DeviceJournal.Open(session,lease,existing with{Workspace=Sample("changed",current)});
        using(tampered.Pin)
        using(tampered.Log)
        {
            var start=State(tampered);
            var end=start.SampleWorkspace(new MountCounters(),tampered.Log,8192,true);
            var fileStream=tampered.Pin.Stream;
            fileStream.Position=400;
            fileStream.WriteByte((byte)(current[400]^1));
            fileStream.Flush(true);
            Require(tampered.Log.Fingerprint==final,"incremental hash alone cannot detect the changed byte");
            Reject<InvalidDataException>(()=>tampered.VerifyFinal(start,end),"must compare held-handle readback");
        }
        var unplug=DeviceJournal.Open(session,lease,existing);
        using(unplug.Pin)
        using(unplug.Log)
        {
            var start=State(unplug);
            connected=target with{DiskNumber=65531};
            Reject<IOException>(()=>unplug.VerifyFinal(start,start.SampleWorkspace(new MountCounters(),unplug.Log,8192,true)),
                "silent inventory change after last commit");
            Require(session.Failed,"loss latched");
        }
        Reject<IOException>(()=>File.ReadAllBytes(path),"session owns the index exclusively until close");
        session.Dispose();
        Require(Sha(image)==hash && Sha(File.ReadAllBytes(existing.Workspace!))==final &&
            Sha(File.ReadAllBytes(path))==made.IndexSha256,"source, index and last complete file unchanged");
        Console.WriteLine($"PASS  {count-before} bound device journal, readback, rollback, tail and late source checks");
    }
}

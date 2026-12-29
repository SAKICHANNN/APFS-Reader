using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Real local NTFS only. Each device session consumes the same immutable
    // memory image over the real reader protocol, with independently driven exit.
    public static async Task DeviceServiceTests()
    {
        int before=count;
        string dir=PrivatePartitionFolder();
        string index=Path.Combine(dir,"source.apfsidx"),work=Path.Combine(dir,"work.apfswork"),
            copy=Path.Combine(dir,"copy.apfswork"),failed=Path.Combine(dir,"interrupted.apfswork");
        var origin=LabCycleOrigin.Fixture(4);
        const ulong T=FreshTime;
        byte[] image=LabCycle.StartVolume(origin,[new(16,2,"base.bin",[7],T,T,T,T)]).Snapshot(LabCycleStage.Clean);
        static string Sha(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
        string sha=Sha(image);
        var device=MockDevice() with {PartitionNumber=7};
        var connected=device;
        int sessions=0,scans=0;
        string fault="";
        Action? onChannelClose=null;
        var channels=new List<SessionChannel>();
        var watchers=new List<ExitSignal>();
        DiscoveryReport Inventory(CancellationToken cancel)
        {
            scans++;
            cancel.ThrowIfCancellationRequested();
            return new([connected],[]);
        }
        Task<Session> Open(Target target,CancellationToken cancel)
        {
            sessions++;
            var child=new ExitSignal(grace:100,probe:()=>fault=="exit-at-close");
            watchers.Add(child);
            if(fault=="open")
            {
                var error=new IOException("synthetic open failure");
                child.Watch.Close(error);
                return Task.FromException<Session>(error);
            }
            var channel=new SessionChannel(image,fault=="timeout"?null:()=>{onChannelClose?.Invoke();child.Fire();});
            channels.Add(channel);
            var power=DevicePower.ForCheck(out _);
            var raw=PartitionSource.ForExitCheck(channel,fault=="mismatch"?target with{DiskNumber=65533}:target,
                child.Watch,power);
            return Task.FromResult(Session.FinishPhysical(raw,cancel));
        }
        var service=new DeviceWorkspaces(device,Open,Inventory);
        async Task Refuse<E>(Func<Task> job,string why,string? match=null) where E:Exception
        {
            try{await job();}
            catch(E error) when(match==null || error.Message.Contains(match,StringComparison.Ordinal)){count++;return;}
            throw new Exception("unexpected device action success: "+why);
        }

        Require(service.IndexBytes==224 && sessions==0 && scans==0,"pure size estimate");
        Reject<ArgumentException>(()=>new DeviceWorkspaces(device with {HardwareToken=null},Open,Inventory),
            "must reacquire hardware identity");
        await Refuse<OperationCanceledException>(()=>service.VolumesAsync(new(true)),"canceled before discovery");
        var fake=new DeviceRecoveryRequest(origin.Volume,index,new string('C',64),work);
        await Refuse<ArgumentException>(()=>service.RecoverAsync(fake),"digest and destination required");
        await Refuse<ArgumentException>(()=>service.PreviewAsync(fake with{ExpectedWorkspace=new string('A',64)}),
            "no ambiguous preview");
        await Refuse<ArgumentException>(()=>service.PreviewAsync(fake with{PartitionIndex=work}),"wrong index name");
        Require(scans==0 && sessions==0,"no inventory or UAC for invalid operations");
        connected=device with{DiskNumber=65533};
        await Refuse<IOException>(()=>service.VolumesAsync(),"changed device before opening");
        Require(scans==1 && sessions==0,"no helper after preflight mismatch");
        connected=device;
        var list=await service.VolumesAsync();
        var volume=list.Single();
        Require(volume.PartitionId==device.PartitionId && volume.VolumeId==origin.Volume && volume.Checkpoint==2 &&
            volume.VolumeXid==2 && volume.Files==1 && volume.Folders!=null && sessions==1 && channels.Single().Closes==1,"current readable volume only");
        string paired=Path.ChangeExtension(index,".apfswork");
        Require(DeviceWorkspaces.CompanionIndex(volume.VolumeId,paired)==index,"one explicit guided basename");
        int beforeScans=scans;
        service.PreviewNewPair(volume,paired);
        Reject<IOException>(()=>service.PreviewNewPair(volume,index),"wrong extension");
        Reject<ArgumentException>(()=>service.PreviewNewPair(volume with{PartitionId=Guid.NewGuid()},paired),
            "wrong selected partition");
        Require(sessions==1 && scans==beforeScans && !Directory.EnumerateFiles(dir).Any(),
            "advisory check creates no data or helper");
        await Refuse<ArgumentException>(()=>service.CaptureAsync(volume with{PartitionId=Guid.NewGuid()},index),
            "stale partition selection");
        await Refuse<ArgumentException>(()=>service.CaptureAsync(volume,index,"bad"),"invalid expected partition");
        Require(sessions==1,"invalid capture preflight");
        await Refuse<IOException>(()=>service.CaptureAsync(volume with{Checkpoint=3},index),"stale checkpoint");
        Require(!Directory.EnumerateFiles(dir).Any(),"no staging with a stale volume choice");

        using var started=new ManualResetEventSlim();
        using var resume=new ManualResetEventSlim();
        var pause=new RecoveryNotice(p=>
        {
            if(p.Count!=0 || !p.Step.Contains("完整分区"))return;
            started.Set();
            if(!resume.Wait(TimeSpan.FromSeconds(20)))throw new TimeoutException();
        });
        // A late cancel must never hide the digest of a fully published file
        // if the channel and exit evidence are otherwise both healthy.
        using var afterIndex=new CancellationTokenSource();
        onChannelClose=afterIndex.Cancel;
        var pending=service.CaptureAsync(volume,index,sha,afterIndex.Token,pause);
        try
        {
            if(!started.Wait(TimeSpan.FromSeconds(10)))await pending;
            Require(started.IsSet,"capture first pass");
            await Refuse<InvalidOperationException>(()=>service.VolumesAsync(),"single session until final close");
        }
        finally{resume.Set();}
        var receipt=await pending;
        onChannelClose=null;
        Require(afterIndex.IsCancellationRequested,"late cancel at index publication observed");
        beforeScans=scans;
        Reject<IOException>(()=>service.PreviewNewPair(volume,paired),"index already exists");
        Require(scans==beforeScans && !File.Exists(paired) && receipt.IndexSha256==Sha(File.ReadAllBytes(index)),
            "early collision leaves prior index intact");
        Require(receipt.PartitionSha256==sha && receipt.VolumeId==volume.VolumeId &&
            receipt.IndexSha256==Sha(File.ReadAllBytes(index)) && receipt.Checkpoint==volume.Checkpoint,
            "capture receipt agrees with an independent read");

        var data=new byte[75009];
        new Random(131).NextBytes(data);
        var ends=new List<int>();
        DeviceHistoryRequest history;
        using(var power=DevicePower.ForCheck(out _))
        using(var channel=new SessionChannel(image))
        using(var raw=PartitionSource.ForPowerCheck(channel,device,power))
        using(var original=Session.FinishPhysical(raw))
        {
            var lease=original.RestorePartitionIndex(volume.VolumeId,index,receipt.IndexSha256,()=>new([device],[]));
            var view=original.Inspect(original.Layout.Single());
            var tree=original.Read(view.Selection.Volumes.Single());
            Require(original.CheckSpace().Consistent,"source with allocation proof");
            history=BuildDeviceHistory(original,lease,volume,index,receipt.IndexSha256,Path.Combine(dir,"edits.apfswork"),data,ends);
            string identity=original.IndexedWorkspaceIdentity(lease);
            using var held=WorkspaceFileGuard.OpenAwayFrom(work,true,lease.Exclusion);
            using var log=new WorkspaceLog(held.Stream,identity,true);
            var files=new WorkspaceTree(tree,log,held.AvailableBytes);
            var entry=files.Create(@"\draft.bin",false,WorkspaceTree.Normal);
            files.Write(entry,0,[2,3,4]);
            log.Append("pending"u8);
        }
        var request=fake with{ExpectedIndex=receipt.IndexSha256,Destination=copy};
        byte[] bytes=File.ReadAllBytes(work);
        await Refuse<IOException>(()=>service.PreviewAsync(fake),"wrong index");
        await Refuse<IOException>(()=>service.PreviewAsync(request,volume with{Checkpoint=3}),"stale selection");
        var result=await service.PreviewAsync(request,volume);
        Require(result.SourceSha256==Sha(bytes) && result.RecoveredTailBytes==4096 &&
            result.Generation==2 && !File.Exists(copy),"preview pending tail");
        await Refuse<InvalidDataException>(()=>service.RecoverAsync(request with{ExpectedWorkspace=result.TargetSha256}),
            "prefix digest never authorizes copying");
        request=request with{ExpectedWorkspace=result.SourceSha256};
        using var afterCopy=new CancellationTokenSource();
        onChannelClose=afterCopy.Cancel;
        var published=await service.RecoverAsync(request,volume,afterCopy.Token);
        onChannelClose=null;
        Require(afterCopy.IsCancellationRequested,"late cancel at recovery publication observed");
        using var afterPreview=new CancellationTokenSource();
        onChannelClose=afterPreview.Cancel;
        await Refuse<OperationCanceledException>(()=>service.PreviewAsync(request with{Destination=null,ExpectedWorkspace=null},
            volume,afterPreview.Token),"non-publishing preview remains cancelable");
        onChannelClose=null;
        Require(published==result && Sha(File.ReadAllBytes(copy))==result.TargetSha256 &&
            File.ReadAllBytes(copy).AsSpan().SequenceEqual(bytes.AsSpan(0,checked((int)result.TargetBytes))),
            "matching sealed prefix");
        await Refuse<IOException>(()=>service.RecoverAsync(request),"no overwrite");
        byte[] all=File.ReadAllBytes(history.Workspace);
        int preHistory=sessions;
        int filesBefore=Directory.GetFiles(dir).Length;
        await Refuse<ArgumentException>(()=>service.PreviewEarlierAsync(history with{Volume=volume with{Checkpoint=3}}),
            "receipt belongs to another selection");
        await Refuse<ArgumentException>(()=>service.PreviewEarlierAsync(history with{Workspace=index}),"wrong file type");
        await Refuse<ArgumentOutOfRangeException>(()=>service.PreviewEarlierAsync(history,0),"no arbitrary offset");
        await Refuse<OperationCanceledException>(()=>service.PreviewEarlierAsync(history,cancel:new(true)),"early cancellation");
        Require(sessions==preHistory,"invalid history input never starts a helper");
        var last=await service.PreviewEarlierAsync(history);
        var step=await service.PreviewEarlierAsync(history,2);
        Require(last.CurrentGeneration==4 && last.Generation==3 && last.TargetBytes==ends[3] &&
            last.SourceBytes==all.Length && last.SourceSha256==Sha(all) && last.TargetSha256==Sha(all[..ends[3]]) &&
            last.Changes==new WorkspaceChanges(1,new(LastName,data.Length),null,null),"before deletion");
        Require(step.Generation==2 && step.TargetBytes==ends[2] && step.TargetSha256==Sha(all[..ends[2]]) &&
            step.Blocks==2 && step.PayloadBytes==data.Length &&
            step.Changes==new WorkspaceChanges(1,new(EarlierName,data.Length),null,null),"before rename");
        await Refuse<ArgumentOutOfRangeException>(()=>service.PreviewEarlierAsync(history,4),"current is not earlier");
        await Refuse<WorkspaceHistoryUnavailable>(()=>service.PreviewEarlierAsync(history with{Workspace=work}),
            "cannot walk an interrupted log");
        await Refuse<InvalidDataException>(()=>service.PreviewEarlierAsync(history with{Workspace=copy}),
            "same volume, different complete log");
        using(var held=File.Open(history.Workspace,FileMode.Open,FileAccess.Read,FileShare.None))
            await Refuse<IOException>(()=>service.PreviewEarlierAsync(history),"exclusive inspection");
        using var stopHistory=new CancellationTokenSource();
        onChannelClose=stopHistory.Cancel;
        await Refuse<OperationCanceledException>(()=>service.PreviewEarlierAsync(history,cancel:stopHistory.Token),
            "no stale preview on late cancellation");
        onChannelClose=null;
        Require(Directory.GetFiles(dir).Length==filesBefore && File.ReadAllBytes(history.Workspace).SequenceEqual(all),
            "earlier previews do not create or modify files");
        string At(string name)=>Path.Combine(dir,name+".apfswork");
        string restored=At("restored"),blocked=At("blocked"),uncertain=At("uncertain");
        int beforeCopies=sessions;
        await Refuse<IOException>(()=>service.SaveEarlierAsync(history,history.Workspace.ToUpperInvariant(),step),"in-place");
        await Refuse<IOException>(()=>service.SaveEarlierAsync(history,work,step),"another existing file");
        await Refuse<IOException>(()=>service.SaveEarlierAsync(history,index,step),"wrong extension");
        await Refuse<InvalidDataException>(()=>service.SaveEarlierAsync(history,restored,
            step with{SourceSha256=step.TargetSha256}),"wrong original");
        Require(sessions==beforeCopies,"no helper for invalid copy paths or mismatched receipt");
        foreach(var bad in new[]{step with{SourceId=new('0',64)},step with{SourceBytes=step.SourceBytes+4096},
            step with{CurrentGeneration=5},step with{Generation=1},step with{Changes=last.Changes},
            step with{TargetBytes=step.TargetBytes-4096},step with{TargetSha256=last.TargetSha256},
            step with{PayloadBytes=0},step with{Blocks=1}})
            await Refuse<InvalidDataException>(()=>service.SaveEarlierAsync(history,restored,bad),
                "changed step details");
        Require(!File.Exists(restored) && Directory.GetFiles(dir).Length==filesBefore,"nothing staged after mismatch");
        using var cancelCopy=new CancellationTokenSource();
        var beforePublish=new RecoveryNotice(p=>{if(p.Step.StartsWith("准备发布",StringComparison.Ordinal))cancelCopy.Cancel();});
        await Refuse<OperationCanceledException>(()=>service.SaveEarlierAsync(history,blocked,step,cancelCopy.Token,beforePublish),
            "cancel before final rename");
        Require(!File.Exists(blocked) && Directory.GetFiles(dir,"*.partial").Length==1,"no usable partial file");
        using var afterHistory=new CancellationTokenSource();
        onChannelClose=afterHistory.Cancel;
        var exact=await service.SaveEarlierAsync(history,restored,step,afterHistory.Token);
        onChannelClose=null;
        Require(afterHistory.IsCancellationRequested && exact==step && Sha(File.ReadAllBytes(restored))==step.TargetSha256 &&
            File.ReadAllBytes(restored).SequenceEqual(all[..ends[2]]),"publish exact inspected prefix once");
        await Refuse<IOException>(()=>service.SaveEarlierAsync(history,restored,last),"no overwrite of earlier copy");
        ReadSavedDeviceHistory(history,restored,step,data,image,device);
        fault="exit-at-close";
        await Refuse<IOException>(()=>service.SaveEarlierAsync(history,uncertain,last),"no claim after failed close","关闭前");
        Require(File.ReadAllBytes(uncertain).SequenceEqual(all[..ends[3]]) &&
            File.ReadAllBytes(history.Workspace).SequenceEqual(all) && File.ReadAllBytes(restored).SequenceEqual(all[..ends[2]]),
            "late failure cannot modify the source or the separate checked copy");
        await Refuse<IOException>(()=>service.PreviewEarlierAsync(history),"no earlier result after late channel fault","关闭前");
        await Refuse<IOException>(()=>service.RecoverAsync(request with{Destination=failed}),
            "no receipt after close fault even with complete file","关闭前");
        Require(File.Exists(failed) && Sha(File.ReadAllBytes(failed))==result.TargetSha256,
            "late close fault retained separately");
        foreach(string reason in new[]{"open","timeout","mismatch","exit-at-close"})
        {
            fault=reason;
            await Refuse<IOException>(()=>service.VolumesAsync(),reason,
                reason=="mismatch"?"不符":reason=="exit-at-close"?"关闭前":"未确认读取助手退出");
        }
        fault="";
        Require((await service.VolumesAsync()).Single()==volume,"recover after failed single-use operations");
        await Task.WhenAll(watchers.Select(w=>w.Released.Task)).WaitAsync(TimeSpan.FromSeconds(4));
        Require(watchers.Count==sessions && watchers.All(w=>w.Releases==1) &&
            channels.Count==sessions-1 && channels.All(c=>c.Closes==1),"all protocol channels retired");
        Require(sha==Sha(image) && receipt.IndexSha256==Sha(File.ReadAllBytes(index)) &&
            File.ReadAllBytes(work).SequenceEqual(bytes),"partition, index, and original journal unchanged");
        Console.WriteLine($"PASS  {count-before} device service checks, {sessions} synthetic sessions");
    }
}

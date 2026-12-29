using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;
using static Apfs.Core.PartitionScanStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    // End-to-end capture over the ordered reader protocol, with a memory-only
    // source, simulated process exit and private NTFS outputs. Never discovery,
    // shell interaction, driver installation or physical device handles.
    public static async Task CaptureDeviceChecks()
    {
        const int mib=64;
        const ulong time=FreshTime;
        const string entry=@"\海边.bin";
        string dir=PrivatePartitionFolder();
        var small=LabCycleOrigin.Fixture(4);
        var origin=LabCycleOrigin.ForLarge(mib,small.Container,small.Volume,"摄影归档",small.Created);
        byte[] data=new byte[98317];
        new Random(712).NextBytes(data);
        byte[] source=LabCycle.StartVolume(origin,[new(16,2,"海边.bin",data,time,time,time,time)])
            .Snapshot(LabCycleStage.Clean);
        string Sha(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        string raw=Sha(source);
        var target=MockDevice() with{PartitionNumber=7,Size=source.Length,DiskSize=128L<<20};
        byte[] presented=source;
        var channels=new List<SessionChannel>();
        var exits=new List<ExitSignal>();
        DiscoveryReport Inventory()=>new([target],[]);
        Task<Session> Open(Target request,CancellationToken cancel)
        {
            Require(request==target && !cancel.IsCancellationRequested,"selected synthetic device only");
            var child=new ExitSignal();
            var channel=new SessionChannel(presented,child.Fire);
            channels.Add(channel);
            exits.Add(child);
            return Task.FromResult(Session.FinishPhysical(PartitionSource.ForExitCheck(channel,request,
                child.Watch,DevicePower.ForCheck(out _)),cancel));
        }
        var service=new DeviceWorkspaces(target,Open,_=>Inventory());
        var selected=(await service.VolumesAsync()).Single();
        Require(selected.VolumeId==origin.Volume && selected.Files==1 && target.Size==mib<<20,"full synthetic partition");
        foreach(string test in new[]{"cancel","different","offline"})
        {
            string refused=Path.Combine(dir,test+".apfsidx");
            using var stop=new CancellationTokenSource();
            presented=test=="different"?source.ToArray():source;
            bool triggered=false;
            int requests=0;
            void Pulse(ScanProgress p)
            {
                if(triggered || p.PartitionStage!=(test=="different"?ConfirmRead:FirstRead) || p.Count!=16<<20)return;
                triggered=true;
                requests=channels[^1].Requests;
                if(test=="cancel")stop.Cancel();
                else if(test=="different")presented[16<<20]^=1;
                else channels[^1].Break=true;
            }
            bool rejected=false;
            try{await service.CaptureAsync(selected,refused,raw,stop.Token,new RecoveryNotice(Pulse));}
            catch(OperationCanceledException) when(test=="cancel" && stop.IsCancellationRequested){rejected=true;}
            catch(IOException) when(test!="cancel"){rejected=true;}
            Require(rejected && triggered && !File.Exists(refused) && channels[^1].Closes==1 &&
                channels[^1].Requests==requests+(test=="cancel"?0:1),"refuse at exact boundary "+test);
            var partial=Directory.GetFiles(dir,"*.partial").Select(p=>new FileInfo(p).Length).Order().ToArray();
            Require(partial.SequenceEqual(test switch
            {
                "cancel"=>new long[]{0},
                "different"=>[0,mib*32],
                _=>[0,0,mib*32]
            }),"never leave a full footer on failed source confirmation "+test);
            Console.WriteLine($"REJECT  {test} {requests} -> {channels[^1].Requests}");
        }
        presented=source;
        string log=Path.Combine(dir,"编辑.apfswork");
        string index=DeviceWorkspaces.CompanionIndex(origin.Volume,log);
        service.PreviewNewPair(selected,log);
        var phases=new List<ScanProgress>();
        var receipt=await service.CaptureAsync(selected,index,raw,progress:new RecoveryNotice(phases.Add));
        Require(phases.Select(p=>p.PartitionStage).Distinct().SequenceEqual([FirstRead,ConfirmRead,CheckIndex,SaveIndex]) &&
            channels[^1].Closes==1 && channels[^1].Requests>=2*mib,"read and exit before publication receipt");
        foreach(var phase in new[]{FirstRead,ConfirmRead})
            Require(phases.Where(p=>p.PartitionStage==phase && p.Total==source.Length).Select(p=>p.Count)
                .SequenceEqual([0,16<<20,32<<20,48<<20,64<<20]),"every phase reports bytes");
        byte[] table=File.ReadAllBytes(index);
        Require(receipt.PartitionSha256==raw && receipt.IndexBytes==table.Length &&
            receipt.IndexSha256==Sha(table) && table.Length==mib*32+96 && !File.Exists(log),"trusted separate receipt");
        for(int i=0;i<mib;i++)Require(table.AsSpan(i*32,32).SequenceEqual(SHA256.HashData(source.AsSpan(i<<20,1<<20))),
            "complete table in source order");
        string saved="";
        foreach(bool create in new[]{true,false})
        {
            using var power=DevicePower.ForCheck(out _);
            using var pipe=new SessionChannel(source);
            using var rawSource=PartitionSource.ForPowerCheck(pipe,target,power);
            using var s=Session.FinishPhysical(rawSource);
            var lease=s.RestorePartitionIndex(origin.Volume,index,receipt.IndexSha256,Inventory);
            var view=s.Inspect(s.Layout.Single());
            var volume=s.Read(view.Selection.Volumes.Single());
            Require(s.CheckSpace().Consistent && Contents(volume,entry).SequenceEqual(data),"read original content");
            using var held=WorkspaceFileGuard.OpenAwayFrom(log,create,lease.Exclusion);
            using var journal=new WorkspaceLog(held.Stream,s.IndexedWorkspaceIdentity(lease),create);
            journal.StartFingerprint();
            var tree=new WorkspaceTree(volume,journal,held.AvailableBytes);
            var original=tree.Find(entry)!;
            if(create)
            {
                tree.Write(original,4095,[31,32,33]);
                saved=journal.Fingerprint!;
            }
            var copy=data.ToArray();
            copy[4095]=31;copy[4096]=32;copy[4097]=33;
            byte[] result=new byte[data.Length];
            Require(tree.Read(original,0,result)==data.Length && result.SequenceEqual(copy) &&
                journal.Fingerprint==saved && journal.Generation==1 && journal.RecoveredTailBytes==0 &&
                Contents(volume,entry).SequenceEqual(data),"cross-page write survives close and replay");
        }
        await Task.WhenAll(exits.Select(e=>e.Released.Task)).WaitAsync(TimeSpan.FromSeconds(5));
        Require(channels.Count==5 && channels.All(c=>c.Closes==1) && exits.All(e=>e.Releases==1) &&
            Sha(source)==raw && Sha(File.ReadAllBytes(index))==receipt.IndexSha256 &&
            Sha(File.ReadAllBytes(log))==saved,"independent source, index, journal and close evidence");
        Console.WriteLine($"MATCH  {raw} {receipt.IndexSha256} {saved}");
        Console.WriteLine("PASS  64 MiB synthetic device capture, canceled, offline, changed, local edit and reopen");
    }
}

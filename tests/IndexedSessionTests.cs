using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Fixed APFS bytes travel through the actual partition protocol reader.
    // Only the .apfsidx and .apfswork files use actual local NTFS.
    public static async Task IndexedSessionTests()
    {
        string dir=PrivatePartitionFolder();
        string path=Path.Combine(dir,"p.apfsidx"),journal=Path.Combine(dir,"p.apfswork");
        const string hash="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
        const string file=@"\读取测试\分段数据.bin",local=@"\overlay.bin";
        byte[] image=File.ReadAllBytes(Path.Combine("artifacts","sample","DemoTimeline.apfs"));
        string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
        Require(Hash(image)==hash,"known demonstration partition");
        Target original=MockDevice();
        Target connected=original;
        DiscoveryReport Inventory()=>new([connected],[]);
        var reference=new Container(new BufferSource(image)).OpenBest();
        var volume=reference.Volumes.Single();
        var plain=reference.Read(volume);
        int extent=checked((int)plain.Find(file)!.Data!.Mapping!.Parts[0].Physical+17);
        byte[] content=Contents(plain,file);
        PartitionIndexReceipt receipt;
        using(var power=DevicePower.ForCheck(out _))
        using(var channel=new SessionChannel(image))
        using(var raw=PartitionSource.ForPowerCheck(channel,original,power))
        using(var session=Session.FinishPhysical(raw))
        {
            receipt=session.CreatePartitionIndex(volume.Uuid,path,hash,Inventory);
            Require(receipt.IndexBytes==224 && receipt.PartitionSha256==hash &&
                receipt.Checkpoint==20 && receipt.VolumeId==volume.Uuid &&
                receipt.IndexSha256==Hash(File.ReadAllBytes(path)) && session.Catalog==null &&
                session.Active==null && channel.Requests>=8 && session.HelperExit==raw.HelperExit,
                "fully checked receipt without entering an editable session");
        }
        string pin=receipt.IndexSha256,identity="";
        string expected="";
        using(var power=DevicePower.ForCheck(out _))
        using(var channel=new SessionChannel(image))
        using(var raw=PartitionSource.ForPowerCheck(channel,original,power))
        using(var session=Session.FinishPhysical(raw))
        {
            Reject<IOException>(()=>session.RestorePartitionIndex(volume.Uuid,path,new string('A',64),Inventory),
                "caller-held receipt required");
            var stale=session.Preview(session.Layout.Single());
            var lease=session.RestorePartitionIndex(volume.Uuid,path,pin,Inventory);
            Require(!session.Failed && session.Device==original && session.ImageCheck==null &&
                lease.Source.IndexSha256==pin && session.HelperExit==raw.HelperExit,"lease preserves helper ownership");
            Reject<InvalidDataException>(()=>session.Read(stale,stale.Selection.Volumes.Single()),"old unverified preview");
            Reject<IOException>(()=>session.Inspect(session.Layout.Single(),16),"historical selection");
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            Require(view.Container.Uses(lease.Source) && session.CheckSpace().Consistent,"verified view and allocation");
            Reject<NotSupportedException>(()=>session.WorkspaceIdentity(),"cannot use image-only identity");
            identity=session.IndexedWorkspaceIdentity(lease);
            Require(identity.Length==64 && identity!=pin && identity!=receipt.PartitionSha256,"distinct workspace identity");
            using var held=WorkspaceFileGuard.OpenAwayFrom(journal,true,lease.Exclusion);
            using var log=new WorkspaceLog(held.Stream,identity,true);
            log.StartFingerprint();
            var tree=new WorkspaceTree(catalog,log,held.AvailableBytes);
            var node=tree.Create(local,false,WorkspaceTree.Normal);
            tree.Write(node,0,[2,7,11]);
            tree.Write(tree.Find(file)!,8,[33,35]);
            Require(log.Generation==3 && log.Fingerprint!=null,"independent commits");
            expected=log.Fingerprint!;
            Require(Hash(image)==hash && Contents(catalog,file).SequenceEqual(content),"source unchanged");
            Console.WriteLine($"BOUND  {log.Generation} commits, {channel.Requests} bridge requests");
        }
        Require(Hash(File.ReadAllBytes(journal))==expected,"external journal hash");
        var different=original with{DiskId=Guid.NewGuid(),PartitionId=Guid.NewGuid()};
        connected=different;
        using(var power=DevicePower.ForCheck(out _))
        using(var channel=new SessionChannel(image))
        using(var raw=PartitionSource.ForPowerCheck(channel,connected,power))
        using(var session=Session.FinishPhysical(raw))
        {
            Reject<IOException>(()=>session.RestorePartitionIndex(volume.Uuid,path,pin,Inventory),
                "different GPT device with all the same contents");
            string path2=Path.Combine(dir,"other.apfsidx");
            var other=session.CreatePartitionIndex(volume.Uuid,path2,hash,Inventory);
            var lease=session.RestorePartitionIndex(volume.Uuid,path2,other.IndexSha256,Inventory);
            var view=session.Inspect(session.Layout.Single());
            session.Read(view.Selection.Volumes.Single());
            session.CheckSpace();
            string fresh=session.IndexedWorkspaceIdentity(lease);
            Require(fresh!=identity && other.IndexSha256!=pin && other.BindingSha256!=receipt.BindingSha256,
                "equal APFS data on another source needs a separate log");
            using var held=WorkspaceFileGuard.OpenAwayFrom(journal,false,lease.Exclusion);
            Reject<InvalidDataException>(()=>{using var wrong=new WorkspaceLog(held.Stream,fresh,false);},"wrong binding");
        }
        connected=original with{DiskNumber=65533,WindowsDriveLetter='Q'};
        foreach(string fault in new[]{"power","body","inventory"})
        {
            using var power=DevicePower.ForCheck(out var trip);
            using var channel=new SessionChannel(image);
            using var raw=PartitionSource.ForPowerCheck(channel,connected,power);
            var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var resume=new ManualResetEventSlim();
            var limit=TimeSpan.FromSeconds(8);
            raw.Interrupted+=()=>{entered.TrySetResult();resume.Wait(limit);};
            using var session=Session.FinishPhysical(raw);
            var lease=session.RestorePartitionIndex(volume.Uuid,path,pin,Inventory);
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            session.CheckSpace();
            Require(session.IndexedWorkspaceIdentity(lease)==identity,"new disk number, explicit fresh open");
            using var held=WorkspaceFileGuard.OpenAwayFrom(journal,false,lease.Exclusion);
            using var log=new WorkspaceLog(held.Stream,identity,false);
            log.StartFingerprint();
            Require(log.Fingerprint==expected && log.Generation==3 && log.RecoveredTailBytes==0,"matching log");
            var overlay=new WorkspaceTree(catalog,log,held.AvailableBytes);
            var saved=overlay.Find(local)!;
            byte[] buffer=new byte[3];
            Require(overlay.Read(saved,0,buffer)==3 && buffer is [2,7,11] &&
                overlay.Read(overlay.Find(file)!,8,buffer)==3 && buffer[0]==33 && buffer[1]==35,"replayed pages");
            var counters=new MountCounters();
            var entry=catalog.Find(file)!;
            using var tail=new DecodedTail(catalog,entry,new TailBudget(),counters);
            tail.Read(entry,0,new byte[1],0);
            tail.Read(entry,1,new byte[1],1);
            Require(counters.DecodedTailBytes==1,"tail primed");
            int signals=0;
            var noticed=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            catalog.Invalidated+=_=>{Interlocked.Increment(ref signals);noticed.TrySetResult();};
            try
            {
                if(fault=="power")
                {
                    trip(4);
                    await entered.Task.WaitAsync(limit);
                    Require(signals==0 && session.InterruptionReason==DevicePower.Message,"power latch before callback");
                }
                if(fault=="body")
                {
                    image[extent]^=1;
                    Reject<IOException>(()=>Contents(catalog,file),"block mismatch through actual catalog");
                }
                if(fault=="inventory")
                {
                    connected=original;
                    Reject<IOException>(()=>lease.Revalidate(),"live device number changed");
                }
                int before=channel.Requests;
                Require(session.Failed && catalog.Faulted && lease.Source.InterruptionReason!=null,"shared loss latch");
                Reject<IOException>(()=>catalog.Verify(false),"catalog fast path");
                Reject<IOException>(()=>tail.Read(entry,2,new byte[1],2),"no cached tail after source failure");
                Reject<IOException>(()=>overlay.Read(saved,0,buffer),"even fully local pages stop");
                Reject<WorkspaceRefused>(()=>overlay.Write(saved,0,[9]),"no new commit");
                Require(channel.Requests==before && counters.DecodedTailBytes==1 && log.Generation==3 &&
                    log.Fingerprint==expected,"no late reads or writes");
            }
            finally
            {
                if(fault=="body")image[extent]^=1;
                resume.Set();
            }
            await noticed.Task.WaitAsync(limit);
            Require(signals==1,"one source notification");
            Console.WriteLine("STOP  "+fault+" generation="+log.Generation);
        }
        Require(Hash(image)==hash && Hash(File.ReadAllBytes(path))==pin && Hash(File.ReadAllBytes(journal))==expected,
            "immutable source, prior log and index");
        Console.WriteLine("PASS  indexed session, replacement device, renumber, overlay replay and cached loss");
    }
}

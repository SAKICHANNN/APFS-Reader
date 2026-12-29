using Apfs.Core;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void PhysicalSourceBindingTests()
    {
        int before=count;
        var original=new Target(3,2,"fixture","USB",512,16<<20,1<<20,4<<20,
            new("23E7492F-36C7-41FD-8EF7-B0A2CAF90DFC"),new("6B702AC8-3848-45ED-97AB-A633CC17B32C"))
            {HardwareToken=Discovery.Token("fixture","fixture")};
        static DiscoveryReport Report(params Target[] list)=>new(list,[]);
        var report=Report(original);
        var origin=LabCycleOrigin.Fixture(4);
        const ulong T=FreshTime;
        var revision=new LabCycleRevision(16,2,"sample",[1,2,3],T,T,T,T);
        var transaction=LabCycle.StartVolume(origin,[revision]);
        byte[] image=transaction.Snapshot(LabCycleStage.Clean);
        using var bytes=new BufferSource(image);
        PhysicalSourceBinding Bind(Target source)=>PhysicalSourceBinding.Capture(source,Report(source),bytes,origin.Volume);
        var first=Bind(original);
        Require(first.ContainerId==origin.Container && first.VolumeId==origin.Volume &&
            first.CheckpointXid==2 && first.VolumeXid==2 && first.Length==image.Length,"latest synthetic volume");
        Require(first.Fingerprint.Length==64 && Bind(original).Fingerprint==first.Fingerprint,"deterministic metadata");
        Require(first.Fingerprint=="5B157AD49DF3C1DAD81FCCF474050B6C6EFFC562E729F38858BC0367428E059D",
            "stable v1 synthetic vector across separate processes");
        first.Revalidate(report,bytes);
        var letter=original with{WindowsDriveLetter='Z'};
        first.Revalidate(Report(letter),bytes);
        var moved=original with{DiskNumber=7};
        Reject<IOException>(()=>first.Revalidate(Report(moved),bytes),"no live renumbering");
        Reject<IOException>(()=>first.Exclude(()=>Report(moved)).Verify(),"destination still excludes the pinned disk");
        var next=first.Reconnect(moved,Report(moved),bytes);
        Require(first.Selected.DiskNumber==3 && next.Exclude(()=>Report(moved)).Verify().DiskNumber==7 &&
            next.Fingerprint==first.Fingerprint,"explicit reconnection returns a new exclusion");
        var differentToken=original with{HardwareToken=Discovery.Token("fixture","other")};
        Require(Bind(differentToken).Fingerprint==first.Fingerprint &&
            Bind(original with{Model="display",WindowsDriveLetter='X'}).Fingerprint==first.Fingerprint,
            "process token and display properties never enter the durable fingerprint");
        Reject<IOException>(()=>first.Reconnect(differentToken,Report(differentToken),bytes),"changed hardware");
        foreach(var changed in new[]{original with{DiskId=Guid.NewGuid()},original with{PartitionId=Guid.NewGuid()},
            original with{PartitionNumber=1},original with{DiskSize=17<<20},original with{Offset=2<<20},
            original with{Sector=4096}})
        {
            Require(Bind(changed).Fingerprint!=first.Fingerprint,"different GPT or geometry changes fingerprint");
            Reject<IOException>(()=>first.Reconnect(changed,Report(changed),bytes),"cannot reconnect to changed mapping");
        }
        var longer=original with{Size=5<<20};
        Reject<IOException>(()=>Bind(longer),"wrong reader length");
        using(var tail=new BufferSource([..image,..new byte[1<<20]]))
            Require(PhysicalSourceBinding.Capture(longer,Report(longer),tail,origin.Volume).Fingerprint!=first.Fingerprint,
                "partition length is independent of container length");
        foreach(var invalid in new[]{original with{PartitionId=Guid.Empty},original with{DiskId=Guid.Empty},
            original with{Sector=0},original with{Offset=511},original with{PartitionNumber=0}})
            Reject<InvalidDataException>(()=>Bind(invalid),"missing or invalid GPT fields");
        foreach(var invalid in new[]{original with{HardwareToken=null},original with{HardwareToken=new string('x',64)},
            original with{Model=""},original with{Bus="虚拟磁盘"}})
            Reject<IOException>(()=>Bind(invalid),"untrusted live connection");
        var sibling=original with{PartitionNumber=3,PartitionId=Guid.NewGuid(),Offset=5<<20};
        first.Revalidate(Report(sibling,original),bytes);
        var skipped=new DiscoveryReport([original],[new SkippedPartition(null,1,DiscoverySkipReason.DiskNumberMissing)]);
        foreach(var bad in new[]{Report(),skipped,Report(original,original),Report(moved,original),
            Report(sibling with{Offset=4<<20},original),Report(sibling with{DiskId=Guid.NewGuid()},original),
            Report(sibling with{PartitionNumber=2},original),Report(sibling with{Sector=4096},original),
            Report(sibling with{DiskNumber=7,DiskId=Guid.NewGuid()},original)})
        {
            Reject<IOException>(()=>first.Revalidate(bad,bytes),"incomplete, overlapping or ambiguous source");
            Reject<IOException>(()=>first.Exclude(()=>bad).Verify(),"same validation at write boundary");
        }
        foreach(Guid id in new[]{Guid.Empty,Guid.NewGuid()})
            Reject<InvalidDataException>(()=>PhysicalSourceBinding.Capture(original,report,bytes,id),"no matching volume");
        Reject<OperationCanceledException>(()=>first.Revalidate(report,bytes,new(true)),"cancelled revalidation");
        using(var advanced=new BufferSource(transaction.Next([revision with{Data=[4,5]}]).Snapshot(LabCycleStage.Clean)))
        {
            Reject<IOException>(()=>first.Revalidate(report,advanced),"new checkpoint");
            Reject<IOException>(()=>first.Reconnect(moved,Report(moved),advanced),"new checkpoint on new disk number");
        }
        using(var other=new BufferSource(LabCycle.StartVolume(origin with{Container=Guid.NewGuid()},[revision])
            .Snapshot(LabCycleStage.Clean)))
            Reject<IOException>(()=>first.Revalidate(report,other),"different container, same volume and transaction");
        var container=new Container(bytes);
        var volume=container.OpenBest().Volumes.Single();
        int header=checked((int)volume.Block*4096);
        var modified=image.ToArray();
        modified[header+704]=(byte)'X';
        FixtureChecksum(modified.AsSpan(header,4096));
        using(var changed=new BufferSource(modified))
            Reject<IOException>(()=>first.Revalidate(report,changed),"same UUID and XID, different volume header");
        foreach(var (at,length) in new[]{(16,8),(240,16),(128,8)})
        {
            var missing=image.ToArray();
            missing.AsSpan(header+at,length).Clear();
            FixtureChecksum(missing.AsSpan(header,4096));
            using var invalid=new BufferSource(missing);
            Reject<InvalidDataException>(()=>first.Revalidate(report,invalid),"missing volume transaction, UUID or map");
        }
        var damaged=image.ToArray();
        damaged[checked((int)container.Latest.Block*4096)]^=1;
        using(var fallback=new BufferSource(damaged))
            Reject<InvalidDataException>(()=>first.Revalidate(report,fallback),"no fallback to older checkpoint");
        int reads=0;
        using var racing=new BufferSource(image.ToArray());
        racing.ReadTrace=(at,_)=>{if(at==header && ++reads==2)racing.ChangeByteForTest(header);};
        Reject<InvalidDataException>(()=>first.Revalidate(report,racing),"volume changes during capture");
        Console.WriteLine($"PASS  {count-before} synthetic physical source binding checks");
    }
}

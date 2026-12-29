using Apfs.Core;
using Apfs.Device;
using System.Runtime.InteropServices;
using System.Text.Json;
using Row=Apfs.Device.Discovery.Row;
using Reason=Apfs.Device.DiscoverySkipReason;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void DiscoveryReportTests()
    {
        // Only inventory fields. A mount path or unknown property lookup fails the test.
        const string serial="synthetic-private-serial",unique="synthetic-private-id";
        var diskId=new Guid("5f4655b4-bd47-4a94-9972-10e374ce8094");
        var partId=new Guid("6755f296-52af-4751-a480-647d2341ab0f");
        var otherId=new Guid("7f241527-88e0-442b-b774-a59d6fdb798f");
        Row Make(bool disk,params (string Key,object? Value)[] changes)
        {
            Dictionary<string,object?> fields=new()
            {
                ["IsBoot"]=false,["IsSystem"]=false,["Guid"]=(disk?diskId:partId).ToString("B")
            };
            if(disk)
            {
                fields["Number"]=2;fields["PartitionStyle"]=(ushort)2;
                fields["IsClustered"]=false;fields["IsOffline"]=false;
                fields["BusType"]=(ushort)7;fields["FriendlyName"]=" USB\u202Ereader ";
                fields["UniqueId"]=unique;fields["SerialNumber"]=serial;
                fields["LogicalSectorSize"]=512u;fields["Size"]="6291456";
            }
            else
            {
                fields["DiskNumber"]=2u;fields["PartitionNumber"]=1u;fields["DriveLetter"]=null;
                fields["GptType"]=Partition.ApfsType.ToString("B");
                fields["Offset"]="1048576";fields["Size"]="4194304";
            }
            foreach(var (key,value) in changes)fields[key]=value;
            return new(name=>fields[name]);
        }
        Row Disk(params (string,object?)[] edits)=>Make(true,edits);
        Row Part(params (string,object?)[] edits)=>Make(false,edits);
        Row NonApfs(object? type)=>new(name=>name=="GptType"?type:throw new Exception("unrelated partition"));

        var expected=new Target(2,1,"USB reader","USB",512,6<<20,1<<20,4<<20,diskId,partId)
            {HardwareToken=Discovery.Token(unique,serial)};
        var report=Discovery.Inventory(
            [Disk(("Number",8),("FriendlyName","unrelated-model")),Disk(),
             Disk(("Number",3),("IsBoot",true),("FriendlyName","blocked-model"),("Guid",otherId))],
            [Part(("DiskNumber",3),("Guid",otherId)),NonApfs(null),Part(),NonApfs("invalid"),
             Part(("DiskNumber",8),("GptType",otherId)),Part(("DiskNumber",1))]);
        Require(report.Targets.Count==1 && expected.Matches(report.Targets.Single()) &&
            report.Skipped.SequenceEqual([new SkippedPartition(1,1,Reason.DiskNotFound),new(3,1,Reason.DiskBoot)]),
            "only APFS rows, sorted exclusions and unchanged device identity");
        Discovery.ValidateSelection(expected,report.Targets);
        var challenge=new byte[32];
        var publicIdentity=JsonSerializer.Deserialize<Target>(JsonSerializer.Serialize(expected))!;
        DiscoveryReport Same(Action<int,string,string> observe)=>Discovery.Inventory([Disk()],[Part()],default,observe);
        DiscoveryReport Other(Action<int,string,string> observe)=>Discovery.Inventory(
            [Disk(("SerialNumber",serial+"2"))],[Part()],default,observe);
        DiscoveryReport Missing(Action<int,string,string> observe)=>Discovery.Inventory(
            [Disk(("SerialNumber",""),("UniqueId",""))],[Part()],default,observe);
        var handoff=Discovery.Handoff(expected,challenge,false,default,Same);
        var same=Discovery.Handoff(publicIdentity,challenge,true,default,Same);
        Require(handoff.Proof.Length==64 && same.Proof==handoff.Proof && same.Selected.Matches(expected) &&
            !publicIdentity.HasHardwareToken && !JsonSerializer.Serialize(expected).Contains(serial),"cross-process handoff");
        Require(Discovery.Handoff(publicIdentity,challenge,true,default,Other).Proof!=handoff.Proof,
            "same GPT and capacity but different hardware");
        challenge[31]++;
        Require(Discovery.Handoff(publicIdentity,challenge,true,default,Same).Proof!=handoff.Proof,"fresh proof");
        Reject<IOException>(()=>Discovery.Handoff(expected,challenge,false,default,Other),"no stale parent target");
        Reject<IOException>(()=>Discovery.Handoff(publicIdentity,challenge,true,default,Missing),"no missing hardware proof");
        Reject<IOException>(()=>Discovery.Handoff(publicIdentity with{Sector=4096},challenge,true,default,Same),
            "geometry mismatch");
        foreach((object? raw,char? result) in new (object?,char?)[]
        {
            ((short)70,'F'),((ushort)82,'R'),('G','G'),("z",'Z'),((short)100,'D'),("F:",null),
            (@"F:\",null),("70",null),((short)0,null),((short)-1,null),((ushort)65535,null),
            ("Ｆ",null),("\u202e",null),('\0',null),("",null),(null,null)
        })
        {
            var devices=Discovery.Inventory([Disk()],[Part(("DriveLetter",raw))]).Targets;
            var disk=devices.Single();
            Require(disk.WindowsDriveLetter==result && expected.Matches(disk) && disk.Matches(expected),
                "provider Char16 is display only");
            Discovery.ValidateSelection(expected,devices);
            Require(PartitionSource.Encode(expected).AsSpan().SequenceEqual(PartitionSource.Encode(disk)),
                "letter is never sent to the bridge");
        }
        string display=JsonSerializer.Serialize(report)+report.Targets.Single()+string.Join(" ",report.Skipped);
        foreach(string secret in new[]{serial,unique,expected.HardwareToken!,"blocked-model","unrelated-model",otherId.ToString()})
            Require(!display.Contains(secret,StringComparison.OrdinalIgnoreCase),"no private or unrelated data in report");
        Reject<NotSupportedException>(()=>((IList<Target>)report.Targets).Clear(),"immutable targets");
        Reject<NotSupportedException>(()=>((IList<SkippedPartition>)report.Skipped).Clear(),"immutable diagnostics");
        var empty=Discovery.Inventory([],[]);
        Require(empty.Targets.Count==0 && empty.Skipped.Count==0,"no stale rows from previous inventory");

        HashSet<Reason> seen=[];
        void Skip(Row? disk,Row part,Reason why,int? number=2,int? partition=1)
        {
            var result=Discovery.Inventory(disk==null?[]:[disk],[part]);
            Require(result.Targets.Count==0 && result.Skipped.Count==1 &&
                result.Skipped.Single()==new SkippedPartition(number,partition,why) &&
                result.Skipped.Single().Description.Length>0,"skip reason "+why);
            Reject<IOException>(()=>Discovery.ValidateSelection(expected,result.Targets),"cannot select a skipped row");
            seen.Add(why);
        }
        Skip(Disk(("IsSystem",true)),Part(),Reason.DiskSystem);
        Skip(Disk(("IsBoot",true)),Part(),Reason.DiskBoot);
        Skip(Disk(("IsClustered",true)),Part(),Reason.DiskClustered);
        Skip(Disk(("IsOffline",true)),Part(),Reason.DiskOffline);
        Skip(Disk(("PartitionStyle",1)),Part(),Reason.DiskNotGpt);
        foreach(object? style in new object?[]{null,0,3,"bad"})
            Skip(Disk(("PartitionStyle",style)),Part(),Reason.DiskStateUnknown);
        foreach(object? invalid in new object?[]{null,"bad"})
        {
            Skip(Disk(("Guid",invalid)),Part(),Reason.DiskIdMissing);
            Skip(Disk(),Part(("Guid",invalid)),Reason.PartitionIdMissing);
            Skip(Disk(),Part(("DiskNumber",invalid)),Reason.DiskNumberMissing,null);
        }
        Skip(null,Part(),Reason.DiskNotFound);
        Skip(Disk(("Number",null)),Part(),Reason.DiskNotFound);
        Skip(Disk(),Part(("IsSystem",true)),Reason.PartitionSystem);
        Skip(Disk(),Part(("IsBoot",true),("PartitionNumber",null)),Reason.PartitionBoot,partition:null);
        foreach(string key in new[]{"IsSystem","IsBoot","IsOffline","IsClustered"})
        foreach(object? value in new object?[]{null,0,"false"})
        {
            Skip(Disk((key,value)),Part(),Reason.DiskStateUnknown);
            if(key is "IsSystem" or "IsBoot")Skip(Disk(),Part((key,value)),Reason.PartitionStateUnknown);
        }
        Require(seen.SetEquals(Enum.GetValues<Reason>()),"every diagnostic covered");

        // Hardware identifiers remain optional. GPT identifiers and geometry do not.
        var noToken=Discovery.Inventory([Disk(("UniqueId",null),("SerialNumber"," "))],[Part()]);
        Require((expected with{HardwareToken=null}).Matches(noToken.Targets.Single()),"optional hardware identity");
        Reject<IOException>(()=>Discovery.ValidateSelection(expected,noToken.Targets),"lost hardware identity on recheck");
        Reject<IOException>(()=>Discovery.Inventory([Disk(),Disk()],[Part()]),"duplicate disk number");
        Reject<IOException>(()=>Discovery.Inventory([Disk(("IsBoot",true)),Disk()],[Part()]),"conflicting disk status");
        foreach(bool sameDisk in new[]{true,false})
        {
            var clone=Discovery.Inventory([Disk(("Number",4),("Guid",sameDisk?diskId:otherId)),Disk()],
                [Part(("DiskNumber",4),("Guid",sameDisk?otherId:partId)),Part()]);
            Require(clone.Targets.Count==2 && expected.Matches(clone.Targets[0]) &&
                expected.Ambiguous(clone.Targets),"duplicate GPT identities remain visible and ambiguous");
            Reject<IOException>(()=>Discovery.ValidateSelection(expected,clone.Targets),"ambiguous selection");
        }
        foreach(var invalid in new[]{Part(("Offset",513)),Part(("Size",null)),Part(("Guid",Guid.Empty)),
            Part(("PartitionNumber",null)),Part(("PartitionNumber",16385))})
            Reject<InvalidDataException>(()=>Discovery.Inventory([Disk()],[Part(),invalid]),"bad row aborts full inventory");
        foreach(var invalid in new[]{Disk(("LogicalSectorSize",1024)),Disk(("Guid",Guid.Empty)),Disk(("Size",0))})
            Reject<InvalidDataException>(()=>Discovery.Inventory([invalid],[Part()]),"bad disk geometry or identifier");
        Reject<OverflowException>(()=>Discovery.Inventory([Disk()],[Part(("DiskNumber",uint.MaxValue))]),"number overflow");
        Reject<COMException>(()=>Discovery.Inventory([Disk()],[Part(),new Row(_=>throw new COMException())]),
            "provider failure cannot return partial results");
        using var stop=new CancellationTokenSource();
        IEnumerable<Row> CancelAfterOne()
        {
            yield return Part();
            stop.Cancel();
        }
        Reject<OperationCanceledException>(()=>Discovery.Inventory([Disk()],CancelAfterOne(),stop.Token),
            "cancel before publishing last row");
        Reject<OperationCanceledException>(()=>Discovery.Inventory([],[],stop.Token),"cancel before enumeration");
        Console.WriteLine("PASS  synthetic Windows inventory, APFS exclusion reasons, privacy and selection checks");
    }
}

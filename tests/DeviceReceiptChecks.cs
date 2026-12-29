using System.Security.Cryptography;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Independently packed by Python struct >2s16siq16sQ16sQ32s32s, uuid.bytes
    // then hashlib.sha256(body).digest() and urlsafe_b64encode.
    const string DeviceCode="APFS-DEVICE-1.RDF8CQEBECAwQJkRqqq7u8zMAAAABwAAAAAAQAAA3q2-7zQhESIzRBD9LrM1AAAAAAAAAAAUDx4tPEtaaXiHaVpLPC0eDwAAAAAAAAASqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqqrMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzMzOGkue8N_jEV8_c8gq6tkDHMON0e8A0Cfu7P5dLTIfL1";
    const string DevicePartition="7c090101-1020-3040-9911-aaaabbbbcccc";
    const string DeviceVolumeId="0f1e2d3c-4b5a-6978-8769-5a4b3c2d1e0f";

    public static void ReceiptFolderChecks()
    {
        int start=count;
        string root=PrivatePartitionFolder(),leaf="本机版.apfsreceipt",device="改动.apfsdevice";
        string output=Path.Combine(root,leaf),other=Path.Combine(root,device);
        var pair=DeviceWorkspaceReceipt.Parse(DeviceCode);
        const string body="APFS Reader volume receipt v1\r\nBytes=4194304\r\nContainer=deadbeef-3421-1122-3344-10fd2eb33500\r\n"+
            "Volume="+DeviceVolumeId+"\r\nXid=2\r\nSHA256=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\r\nHistory=-\r\n";
        var sum=Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(body)));
        byte[] data=System.Text.Encoding.ASCII.GetBytes(body+"Check="+sum+"\r\n");
        var native=NativeVolumeReceipt.Decode(data);
        Reject<ArgumentException>(()=>new ReceiptFolder(root[..2]).Dispose(),"drive relative folder");
        Reject<ArgumentException>(()=>new ReceiptFolder("here").Dispose(),"relative folder");
        Reject<IOException>(()=>new ReceiptFolder(Path.Combine(root,"不存在")).Dispose(),"do not create a directory");
        using var destination=new ReceiptFolder(root);
        foreach(string name in new[]{@"..\outside.apfsreceipt",@"x\here.apfsreceipt","x/child.apfsreceipt",
            output,"x:other.apfsreceipt","D:relative.apfsreceipt"})
            Reject<ArgumentException>(()=>destination.SaveNew(name,native),"one literal component");
        Reject<OperationCanceledException>(()=>destination.SaveNew(leaf,native,new(true)),"cancel volume");
        Reject<OperationCanceledException>(()=>destination.SaveNew(device,pair,new(true)),"cancel device");
        Reject<IOException>(()=>destination.SaveNew(leaf,pair),"wrong receipt type");
        Reject<IOException>(()=>destination.SaveNew(device,native),"wrong receipt type");
        Reject<IOException>(()=>WorkspaceFileGuard.SaveReceipt(output,native,default,new(1,2,3,4)),"wrong folder identity");
        Reject<IOException>(()=>WorkspaceFileGuard.SaveDeviceReceipt(other,pair,default,new(5,6,7,8)),"wrong device destination");
        Require(!Directory.EnumerateFileSystemEntries(root).Any(),"read-only preflight and refused targets");
        destination.SaveNew(leaf,native);
        Reject<IOException>(()=>destination.SaveNew(leaf,native),"no overwrites within one batch");
        destination.SaveNew(device,pair);
        destination.Dispose();
        Reject<ObjectDisposedException>(()=>destination.SaveNew("another.apfsreceipt",native),"no add after close");
        Require(File.ReadAllBytes(output).SequenceEqual(data) && NativeVolumeReceipt.Load(output).Sha256==native.Sha256 &&
            DeviceWorkspaceReceipt.Load(other).Encode()==DeviceCode && Directory.GetFileSystemEntries(root).Length==2,
            "unchanged independent file formats and no leftover stage");
        Console.WriteLine($"PASS  {count-start} pinned folder checks for device and volume receipts");
    }

    static void CheckDeviceReceiptFile(DeviceWorkspaceReceipt fixture)
    {
        string folder=PrivatePartitionFolder();
        string path=Path.Combine(folder,"工作区.apfsdevice");
        string other=Path.Combine(folder,"工作区.apfsreceipt");
        var canceled=new CancellationToken(true);
        Reject<OperationCanceledException>(()=>fixture.SaveNew(path,canceled),"no save after cancellation");
        Reject<IOException>(()=>fixture.SaveNew(other),"not an image receipt");
        Require(!Directory.EnumerateFileSystemEntries(folder).Any(),"no side effects before create");
        fixture.SaveNew(path);
        byte[] ascii=System.Text.Encoding.ASCII.GetBytes(DeviceCode);
        Require(File.ReadAllBytes(path).SequenceEqual(ascii) && DeviceWorkspaceReceipt.Load(path).Encode()==DeviceCode,
            "exact independent vector on disk");
        Reject<OperationCanceledException>(()=>DeviceWorkspaceReceipt.Load(path,canceled),"cancel on read");
        Reject<IOException>(()=>NativeVolumeReceipt.Load(path),"unexpected extension");
        Reject<IOException>(()=>fixture.SaveNew(path),"no replacement");
        Reject<IOException>(()=>DeviceWorkspaceReceipt.Load(path+":hidden"),"no streams");
        Require(File.ReadAllBytes(path).SequenceEqual(ascii) && Directory.GetFileSystemEntries(folder).Length==1,
            "unchanged and no additional file");
        using(var f=new FileStream(other,FileMode.CreateNew,FileAccess.Write,FileShare.None))f.Write(ascii);
        Reject<InvalidDataException>(()=>NativeVolumeReceipt.Load(other),"renaming cannot change type");
        int changes=0;
        for(int i=0;i<ascii.Length;i++)
        {
            var changed=ascii.ToArray();
            changed[i]^=1;
            Reject<InvalidDataException>(()=>DeviceWorkspaceReceipt.Decode(changed),"changed device file byte");
            changes++;
        }
        int n=0;
        foreach(byte[] bad in new byte[][]{[],[0],[..ascii[..^1]],[..ascii,10],[239,187,191,..ascii],
            [..ascii,..ascii],[..ascii[..245],255],[..ascii[..128],32,..ascii[129..]],new byte[1024]})
        {
            string invalid=Path.Combine(folder,$"bad-{++n}.apfsdevice");
            using(var f=new FileStream(invalid,FileMode.CreateNew,FileAccess.Write,FileShare.None))f.Write(bad);
            Reject<InvalidDataException>(()=>DeviceWorkspaceReceipt.Load(invalid),"reject bad typed device file");
        }
        Console.WriteLine($"PASS  device receipt file {ascii.Length} bytes, {changes} changed bytes, {n} invalid inputs");
    }

    static void DeviceReceiptChecks(Target target,DeviceVolume volume,DriveStatus ended,DriveRequest original)
    {
        var proof=ended.DeviceWorkspace!;
        Guid container=Guid.Parse("deadbeef-3421-1122-3344-10fd2eb33500");
        var fixedStatus=ended with{VolumeId=Guid.Parse(DeviceVolumeId),ContainerId=container,
            DeviceWorkspace=proof with{PartitionId=Guid.Parse(DevicePartition)}};
        var fixture=DeviceWorkspaceReceipt.Parse(DeviceCode);
        Require(DeviceWorkspaceReceipt.Capture(fixedStatus).Encode()==DeviceCode &&
            fixture.PartitionId.ToString()==DevicePartition && fixture.VolumeId.ToString()==DeviceVolumeId &&
            fixture is {PartitionNumber:7,PartitionBytes:4194304,Checkpoint:20,VolumeXid:18} &&
            fixture.ContainerId==container && fixture.IndexSha256==proof.IndexSha256 &&
            fixture.WorkspaceSha256==ended.WorkspaceSha256,"independent device receipt vector");
        string code=DeviceWorkspaceReceipt.Capture(ended).Encode();
        var copy=DeviceWorkspaceReceipt.Parse(code);
        Require(code.Length==246 && copy.Matches(target,volume) &&
            copy.Matches(target with{DiskNumber=1},volume with{Name="alternate label"}) &&
            DeviceWorkspaceReceipt.Capture(ended with{HostPid=1234,Letter='W',SessionId=Guid.NewGuid(),
                SourceName="changed",VolumeName="changed",WorkspaceName="changed.apfswork"}).Encode()==code,
            "portable device receipt has no display names or session identifiers");
        CheckDeviceReceiptFile(fixture);
        var moved=target with{DiskNumber=1};
        var opened=copy.Reopen(moved,volume.VolumeId,'U',original.PartitionIndex!,original.Workspace!);
        Require(opened is {CheckSpace:true,CreateWorkspace:false,Letter:'U',Checkpoint:20,ExpectedVolumeXid:18} &&
            opened.Device==moved && opened.ExpectedIndex==proof.IndexSha256 && opened.ExpectedWorkspace==ended.WorkspaceSha256 &&
            opened.ExpectedContainer==volume.ContainerId && opened.Volume==volume.VolumeId &&
            opened.PartitionIndex==original.PartitionIndex && opened.Workspace==original.Workspace,
            "file and version pins forwarded to the normal request");
        var now=ended with{Letter='U',DeviceWorkspace=proof with{OpeningWorkspaceSha256=copy.WorkspaceSha256},
            WorkspaceSha256=null};
        Require(DeviceWorkspace.Ready(opened,now) && !DeviceWorkspace.Ready(opened,now with{DeviceWorkspace=proof}) &&
            !DeviceWorkspace.Ready(opened,now with{VolumeXid=19}) &&
            !DeviceWorkspace.Ready(opened,now with{DeviceWorkspace=now.DeviceWorkspace! with{IndexSha256=new('1',64)}}),
            "no activation against stale log, volume or index");
        foreach(var changed in new[]{volume with{VolumeId=Guid.NewGuid()},volume with{ContainerId=Guid.NewGuid()},
            volume with{Checkpoint=21},volume with{VolumeXid=19},volume with{PartitionId=Guid.NewGuid()}})
            Require(!copy.Matches(target,changed),"explicit current selection required");
        foreach(var changed in new[]{target with{PartitionId=Guid.NewGuid()},target with{PartitionNumber=6},
            target with{Size=target.Size+512},target with{HardwareToken=null}})
            Reject<ArgumentException>(()=>copy.Reopen(changed,volume.VolumeId,'T',opened.PartitionIndex!,opened.Workspace!),
                "no ambiguous reopen target");
        Reject<ArgumentException>(()=>copy.Reopen(moved,Guid.NewGuid(),null,opened.PartitionIndex!,opened.Workspace!),
            "cannot select volume through receipt");
        Reject<ArgumentException>(()=>copy.Reopen(moved,volume.VolumeId,null,opened.Workspace!,opened.PartitionIndex!),
            "paths not interchangeable");
        foreach(var bad in new[]{ended with{WorkspaceSha256=null},ended with{Errors=1},ended with{ActiveReads=1},
            ended with{OpenReadHandles=1},ended with{DeviceWorkspace=null},ended with{WorkspaceSha256=proof.IndexSha256},
            ended with{NeedsAttention=true},ended with{ReadOnly=true},ended with{RecoveredTailBytes=1},
            ended with{DeviceWorkspace=proof with{PartitionId=Guid.Empty}}})
            Reject<IOException>(()=>DeviceWorkspaceReceipt.Capture(bad),"no portable receipt from uncertain status");
        for(int i=0;i<DeviceCode.Length;i++)
        {
            char[] chars=DeviceCode.ToCharArray();
            chars[i]=chars[i]=='B'?'A':'B';
            Reject<ArgumentException>(()=>DeviceWorkspaceReceipt.Parse(new string(chars)),"single character change");
        }
        foreach(var bad in new[]{null,"",code[..^1],code+" ",code+"\n",code+code,DeviceCode.Replace('_','/'),
            DeviceCode[..32]+"\u202e"+DeviceCode[33..],DeviceCode.Replace('-','+'),code[..14]+new string('A',232)})
            Reject<ArgumentException>(()=>DeviceWorkspaceReceipt.Parse(bad!),"only canonical v1 code");
        byte[] body=Convert.FromBase64String(DeviceCode[14..].Replace('-','+').Replace('_','/'));
        foreach((int start,int length) in new (int,int)[]{(0,2),(2,16),(18,4),(22,8),(30,16),(46,8),(54,16),
            (70,8),(78,32),(110,32),(110,0),(70,0),(29,0)})
        {
            byte[] bytes=body.ToArray();
            if(length!=0)bytes.AsSpan(start,length).Clear();
            else if(start==110)bytes.AsSpan(78,32).CopyTo(bytes.AsSpan(110));
            else bytes[start]=1;
            SHA256.HashData(bytes.AsSpan(0,142),bytes.AsSpan(142));
            string malformed=DeviceCode[..14]+Convert.ToBase64String(bytes).Replace('+','-').Replace('/','_');
            Reject<ArgumentException>(()=>DeviceWorkspaceReceipt.Parse(malformed),"invalid shape even with checksum");
        }
        Console.WriteLine("PASS  device receipt matches independent vector and rejects 246 single-character changes");
    }
}

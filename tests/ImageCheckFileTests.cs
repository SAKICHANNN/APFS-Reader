using Apfs.Reader;
using System.Text;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ImageCheckFileTests()
    {
        int before=count;
        // Independently computed with Python hashlib.sha256 over the first
        // two ASCII lines with full CRLF endings.
        const string digest="0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        const string record="APFS Reader image workspace check v1\r\nWorkspaceSHA256="+digest+"\r\n"+
            "Check=033FDFAD22B2DE52619C9C0F23F3820938353E618B0D0F90BA5823AFE6E1CC2A\r\n";
        byte[] exact=Encoding.ASCII.GetBytes(record);
        var status=new DriveStatus
        {
            SessionId=Guid.NewGuid(),HostPid=333,StartedUtc=DateTimeOffset.UtcNow,Letter='T',
            SourceKind="image",SourceName="private-source.apfs",ContainerId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),
            VolumeName="private label",VolumeSerialNumber=11,VolumeXid=1,Partition=1,Checkpoint=1,Capacity=4L<<20,
            ReadOnly=false,WorkspaceName="private-log.apfswork",WorkspaceGeneration=2,WorkspaceBytes=20480,
            WorkspaceSha256=digest.ToLowerInvariant()
        };
        var check=ImageWorkspaceReceipt.Capture(status);
        Require(exact.Length==192 && check.Encode().AsSpan().SequenceEqual(exact) &&
            check.WorkspaceSha256==digest && ImageWorkspaceReceipt.Decode(exact).WorkspaceSha256==digest,
            "portable path-free workspace check");
        foreach(var bad in new[]{status with{WorkspaceSha256=null},status with{ReadOnly=true},
            status with{WorkspaceBytes=4096},status with{VolumeId=Guid.Empty},status with{RecoveredTailBytes=1},
            status with{NeedsAttention=true},status with{Errors=1},status with{NativeTargetName="other.apfs"},
            status with{SourceKind="device"},status with{ActiveReads=1},status with{OpenReadHandles=1}})
            Reject<InvalidOperationException>(()=>ImageWorkspaceReceipt.Capture(bad),"require clean image disconnect");
        Reject<InvalidDataException>(()=>ImageWorkspaceReceipt.Capture(status with{WorkspaceSha256=new string('0',64)}),
            "placeholder is not a check");
        for(int i=0;i<exact.Length;i++)
        {
            var changed=exact.ToArray();
            changed[i]^=1;
            Reject<InvalidDataException>(()=>ImageWorkspaceReceipt.Decode(changed),"changed byte");
        }
        foreach(byte[] bad in new byte[][]{[],exact[..^1],[..exact,0],Encoding.ASCII.GetBytes(record.ToLowerInvariant()),
            [239,187,191,..exact],Encoding.ASCII.GetBytes(DeviceCode),new byte[768]})
            Reject<InvalidDataException>(()=>ImageWorkspaceReceipt.Decode(bad),"invalid format");
        Reject<InvalidDataException>(()=>NativeVolumeReceipt.Decode(exact),"not a new volume record");
        Reject<InvalidDataException>(()=>DeviceWorkspaceReceipt.Decode(exact),"not a physical device record");
        string dir=PrivatePartitionFolder(),name="版本.apfscheck";
        string path=Path.Combine(dir,name);
        using(var folder=new ReceiptFolder(dir))
        {
            Reject<OperationCanceledException>(()=>folder.SaveNew(name,check,new(true)),"cancel before staging");
            Reject<ArgumentException>(()=>folder.SaveNew(@"..\other.apfscheck",check),"one component only");
            Reject<IOException>(()=>folder.SaveNew("other.apfsreceipt",check),"wrong suffix");
            Reject<IOException>(()=>folder.SaveNew("other.apfsdevice",check),"device suffix");
            Reject<IOException>(()=>folder.SaveNew(name,DeviceWorkspaceReceipt.Parse(DeviceCode)),"wrong type");
            Require(!Directory.EnumerateFileSystemEntries(dir).Any(),"no file after refusal");
            folder.SaveNew(name,check);
            Reject<IOException>(()=>folder.SaveNew(name,check),"existing target");
        }
        Require(File.ReadAllBytes(path).SequenceEqual(exact) &&
            ImageWorkspaceReceipt.Load(path).WorkspaceSha256==digest,"read saved bytes");
        Reject<OperationCanceledException>(()=>ImageWorkspaceReceipt.Load(path,new(true)),"cancel before read");
        Reject<IOException>(()=>ImageWorkspaceReceipt.Load(path+":hidden"),"no alternate stream");
        Reject<IOException>(()=>check.SaveNew(path),"single save cannot replace an existing record");
        string second=Path.Combine(dir,"Studio.apfscheck");
        check.SaveNew(second);
        Require(Directory.EnumerateFileSystemEntries(dir).Count()==2 &&
            File.ReadAllBytes(second).SequenceEqual(exact) && File.ReadAllBytes(path).SequenceEqual(exact),
            "unmodified existing file and no leftover stage");
        Console.WriteLine($"PASS  {count-before} image workspace record checks with {exact.Length} byte changes");
    }
}

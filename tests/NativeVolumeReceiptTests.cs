using System.Text;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void PortableReceipt(DriveStatus ended,string path)
    {
        var receipt=NativeVolumeReceipt.Capture(ended);
        var data=receipt.Encode();
        var decoded=NativeVolumeReceipt.Decode(data);
        var previous=new NativePrevious(path,new(ended.Capacity,ended.NativeContainerId!.Value,
            ended.NativeVolumeId!.Value,ended.VolumeName,ended.NativeXid!.Value,ended.NativeSha256!));
        NativeResumePlan Plan(NativePrevious value)=>new(value,1,0,0,0);
        Require(data.Length<NativeVolumeReceipt.Limit && decoded.Encode().AsSpan().SequenceEqual(data) &&
            decoded.Matches(Plan(previous)) && decoded.HistoryKey==null &&
            !Encoding.ASCII.GetString(data).Contains(ended.NativeTargetName!,StringComparison.OrdinalIgnoreCase) &&
            !Encoding.ASCII.GetString(data).Contains(ended.WorkspaceSha256!,StringComparison.OrdinalIgnoreCase),
            "portable receipt preserves volume identity without paths or unrelated digests");
        foreach(var mismatch in new[]{previous.Expected with {Xid=receipt.Xid+1},previous.Expected with {ContainerId=Guid.NewGuid()},
            previous.Expected with {VolumeId=Guid.NewGuid()},previous.Expected with {Sha256=new string('A',64)},
            previous.Expected with {Bytes=receipt.ImageBytes+4096}})
            Require(!decoded.Matches(Plan(previous with {Expected=mismatch})),"portable receipt is bound to this image");
        foreach(var invalid in new[]{ended with {NativeSha256=null},ended with {OpenReadHandles=1},ended with {Errors=1},
            ended with {ActiveReads=1},ended with {NativeXid=1},ended with {WorkspaceSha256=null},ended with {ReadOnly=true}})
            Reject<InvalidOperationException>(()=>NativeVolumeReceipt.Capture(invalid),"no receipt for pending or failed saving");
        Reject<InvalidDataException>(()=>NativeVolumeReceipt.Capture(ended with {NativeSha256=new string('0',64)}),
            "zero digest is not an independent reference");
        if(ended.Capacity!=4L<<20)return;
        for(int i=0;i<data.Length;i++)
        {
            byte[] altered=(byte[])data.Clone();
            altered[i]^=1;
            Reject<InvalidDataException>(()=>NativeVolumeReceipt.Decode(altered),"one-bit receipt mutation");
        }
        foreach(byte[] malformed in new byte[][]{[],data[..^1],[..data,0],[0xff,..data],new byte[NativeVolumeReceipt.Limit+1]})
            Reject<InvalidDataException>(()=>NativeVolumeReceipt.Decode(malformed),"exact size and end of receipt");
        var content=Encoding.ASCII.GetString(data);
        string body=content[..content.IndexOf("Check=",StringComparison.Ordinal)];
        foreach(var changed in new[]{body.Replace("Xid=3","Xid=0003"),body.Replace("Xid=3","Xid=1"),
            body.Replace("History=-","History=invalid"),body.Replace("History=-","Image=C:\\elsewhere.apfs"),
            body.Replace("Bytes=4194304","Bytes=4194305"),body.Replace("Bytes=4194304","Bytes=4194304\r\nBytes=4194304"),
            body.Replace($"{receipt.VolumeId:D}",$"{receipt.ContainerId:D}"),body.Replace("\r\n","\n")})
        {
            var sum=Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(changed)));
            byte[] inconsistent=Encoding.ASCII.GetBytes(changed+"Check="+sum+"\r\n");
            Reject<InvalidDataException>(()=>NativeVolumeReceipt.Decode(inconsistent),"noncanonical or inconsistent record");
        }
        if(!DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true))return;
        using var pin=new InputPath(Path.GetDirectoryName(path)!);
        string output=Path.ChangeExtension(path,"apfsreceipt");
        var canceled=new CancellationToken(true);
        Reject<OperationCanceledException>(()=>receipt.SaveNew(output,canceled),"canceled before receipt output");
        Require(!File.Exists(output),"cancel creates no receipt");
        foreach(string bad in new[]{path,path+".apfswork",path+".partial",path+".apfsidx",output+":data","receipt.apfsreceipt"})
        {
            Reject<IOException>(()=>receipt.SaveNew(bad),"receipt isolation from other paths");
            Reject<IOException>(()=>NativeVolumeReceipt.Load(bad),"read only receipt files");
        }
        receipt.SaveNew(output);
        Require(NativeVolumeReceipt.Load(output).Matches(Plan(previous)) &&
            File.ReadAllBytes(output).AsSpan().SequenceEqual(data),"receipt commit and independent handle");
        var other=NativeVolumeReceipt.Capture(ended with {NativeSha256=new string('A',64)});
        Reject<IOException>(()=>other.SaveNew(output),"no replacing another receipt");
        Reject<OperationCanceledException>(()=>NativeVolumeReceipt.Load(output,canceled),"cancellation on receipt input");
        using(var busy=new FileStream(output,FileMode.Open,FileAccess.Read,FileShare.None))
            Reject<IOException>(()=>NativeVolumeReceipt.Load(output),"busy file cannot supply a partial receipt");
        Require(NativeVolumeReceipt.Load(output).Matches(Plan(previous)) &&
            File.ReadAllBytes(output).AsSpan().SequenceEqual(data),"original receipt survived refusals");
        Console.WriteLine($"PASS  portable receipt {data.Length} bytes with {data.Length} bit changes rejected");
    }
}

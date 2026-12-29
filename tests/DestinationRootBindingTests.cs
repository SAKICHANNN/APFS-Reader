using System.Buffers.Binary;
using System.Text;
using Apfs.Device;
using Guard=Apfs.Reader.WorkspaceFileGuard;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void DestinationRootBinding()
    {
        int before=count;
        const string name=@"\Device\HarddiskVolume19",root=name+@"\";
        static byte[] Data(string path)
        {
            byte[] bytes=new byte[2+2*path.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(bytes,checked((ushort)(bytes.Length-2)));
            Encoding.Unicode.GetBytes(path,bytes.AsSpan(2));
            return bytes;
        }
        Require(Guard.MatchDeviceRoot(root,Data(name))==name,"two pinned handles refer to the same device");
        foreach(string bad in new[]{name,"",root+"folder",name+"1\\",root.ToLowerInvariant(),@"D:\"})
            Reject<IOException>(()=>Guard.MatchDeviceRoot(bad,Data(name)),"volume root mismatch");
        foreach(string bad in new[]{@"\Device\HarddiskVolume","",name+"\\",name+"\0",name+"z",name+"９",
            @"\Device\Other19",@"\\.\HarddiskVolume19",name+new string('1',1024)})
            Reject<IOException>(()=>Guard.MatchDeviceRoot(bad+"\\",Data(bad)),"ambiguous device");
        byte[] data=Data(name);
        foreach(byte[] invalid in new byte[][]{[],[0],[0,0],data[..^1],data[..^2],[..data,0,0]})
            Reject<IOException>(()=>Guard.MatchDeviceRoot(root,invalid),"truncated or padded name");
        Console.WriteLine($"PASS  {count-before} paired root and volume evidence checks");
    }

    // Explicit Windows-only project fixture. The APFS source, geometry and
    // inventory are synthetic. No raw disk open and no query of an APFS disk.
    public static void DestinationNtfs()
    {
        string repo=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() &&
            DriverLabLocation.Allowed(repo,dedicated:true),"dedicated destination tests only");
        string scratch=Path.Combine(repo,"artifacts","scratch");
        for(var p=new DirectoryInfo(scratch);p!=null;p=p.Parent)
            Require(p.Exists && (p.Attributes&FileAttributes.ReparsePoint)==0,"local scratch ancestry");
        string path=Path.Combine(scratch,"destination-"+Guid.NewGuid().ToString("N")+".apfswork");
        var selected=new Target(65534,1,"synthetic","USB",512,32<<20,1<<20,8<<20,Guid.NewGuid(),Guid.NewGuid())
            {HardwareToken=Discovery.Token("fixture","synthetic")};
        int reads=0;
        var source=new Guard.SourceExclusion(selected,()=>{reads++;return [selected];});
        byte[] marker="APFS Reader destination guard fixture"u8.ToArray();
        using(var created=Guard.OpenAwayFrom(path,true,source))
        {
            Require(reads>=3 && created.Stream.Length==0 && created.Stream.CanWrite,"validated before and after creation");
            created.Stream.Write(marker);
            created.Stream.Flush(true);
        }
        int first=reads;
        using(var existing=Guard.OpenAwayFrom(path,false,source))
        {
            Span<byte> read=stackalloc byte[marker.Length];
            existing.Stream.ReadExactly(read);
            Require(read.SequenceEqual(marker) && existing.Stream.Length==marker.Length && reads>=first+3,
                "pinned local reopen");
        }
        Reject<IOException>(()=>{using var rejected=Guard.OpenAwayFrom(path,true,source);},"no overwrites");
        Require(File.ReadAllBytes(path).SequenceEqual(marker),"preserve existing fixture");
        Console.WriteLine("DESTINATION  "+Path.GetFileName(path));
        Console.WriteLine("PASS  Windows metadata-only destination queries, create, flush, replay and collision");
    }
}

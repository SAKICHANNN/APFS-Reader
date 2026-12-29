using Apfs.Device;
using Apfs.Mount;
using Apfs.Core;
namespace Apfs.Tests;

internal static partial class Suite
{
    internal static Target TestTarget(int sector)=>new(62543,1,"offline","test",sector,6<<20,1<<20,4<<20,
        new("b161c2c7-760c-4565-beec-a38df5a77d97"),new("08555517-2169-466f-b64f-ad78ad0adbec"));
    public static async Task TestBridge(string artifacts)
    {
        using(var verified=PartitionSource.VerifyBinary(Path.Combine(AppContext.BaseDirectory,"Apfs.Bridge.exe")))
            Require(verified.Length>=32768,"pinned reader");
        Reject<IOException>(()=>PartitionSource.VerifyBinary(Path.GetFullPath(Path.Combine(artifacts,"native","Apfs.Bridge.Lab.exe"))),
            "experimental helper forbidden for elevation");
        var expected=File.ReadAllBytes(Path.Combine(artifacts,"sample","Demo.apfs"));
        foreach(int sector in new[]{512,4096})
        {
            var target=TestTarget(sector);
            Console.WriteLine($"Testing fixed image channel {sector}");
            using var source=await PartitionSource.LabAsync(target,artifacts);
            var got=new byte[source.Length];
            source.Read(0,got);
            Require(expected.SequenceEqual(got),"raw digest");
            Parallel.For(0,320,new ParallelOptions{MaxDegreeOfParallelism=6},i=>
            {
                var random=new Random(i);
                int length=random.Next(1,54000);
                int p=i%11==0?expected.Length-length:random.Next(expected.Length-length);
                byte[] range=new byte[length];
                source.Read(p,range);
                Require(range.AsSpan().SequenceEqual(expected.AsSpan(p,length)),"unaligned transfer");
            });
            Reject<InvalidDataException>(()=>source.Read(-1,got.AsSpan(0,4)),"negative request");
            Reject<InvalidDataException>(()=>source.Read(source.Length-1,got.AsSpan(0,2)),"past end");
            var catalog=Open(source);
            Require(catalog.Stats.ReadableFiles==11,"through native partition bridge");
            using(var mount=DriveMount.Start(catalog,TemporaryLetter()))
            {
                var expectedFile=Contents(catalog,"读取测试/分段数据.bin");
                Require(File.ReadAllBytes(Path.Combine(mount.Root,@"读取测试\分段数据.bin")).SequenceEqual(expectedFile),
                    "raw channel to WinFsp");
            }
            Console.WriteLine($"PASS  {sector} full bytes, 320 ranges, catalog and mount");
        }
        var good=TestTarget(512);
        var live=good with{HardwareToken=Discovery.Token("example","private-serial")};
        Require(live.HasHardwareToken && Discovery.Token(" ","")==null &&
            live.Matches(live with{HardwareToken=Discovery.Token(" example ","private-serial")}),"stable process identity");
        Require(!live.ToString().Contains("private-serial") &&
            !System.Text.Json.JsonSerializer.Serialize(live).Contains(live.HardwareToken!),"hardware token kept local");
        Require(Discovery.DisplayModel(" \nUSB\u202E\u0000disk 📸\n ")=="USB  disk 📸","plain display name");
        Require(Discovery.Token("abc","def")!=Discovery.Token("ab","cdef"),"identity field boundaries");
        foreach(var different in new[]{good,live with{HardwareToken=Discovery.Token("example","replacement")},
            live with{Bus="USB"},live with{Model="substitute"}})
            Reject<IOException>(()=>Discovery.ValidateSelection(live,[different]),"hardware change");
        Discovery.ValidateSelection(live,[live,live with{PartitionId=Guid.NewGuid(),PartitionNumber=3}]);
        Reject<IOException>(()=>Discovery.ValidateSelection(live,[live,live with{DiskNumber=3,PartitionId=Guid.NewGuid()}]),"duplicate disk");
        Reject<IOException>(()=>Discovery.ValidateSelection(live,[live,live with{DiskId=Guid.NewGuid(),DiskNumber=3}]),"duplicate partition");
        Console.WriteLine("PASS  private device confirmation, missing IDs, clone ambiguity and hardware changes");
        foreach(var wrong in new[]{good with {DiskId=Guid.NewGuid()},good with {PartitionId=Guid.NewGuid()},
            good with {DiskNumber=100},good with {Size=good.Size-512},good with {Offset=good.Offset+512},
            good with {DiskSize=good.DiskSize+512},good with {PartitionNumber=2}})
        {
            Require(!good.Matches(wrong),"identity mismatch");
            try{using var unexpected=await PartitionSource.LabAsync(wrong,artifacts);}
            catch(IOException){continue;}
            throw new Exception("Accepted media change");
        }
        Console.WriteLine("PASS  identity and geometry substitutions declined");
        string eventName=@"Local\ApfsReader-Unplug-"+Environment.ProcessId;
        using var eject=new EventWaitHandle(false,EventResetMode.ManualReset,eventName,out bool created);
        Require(created,"isolated lab event");
        using var lab=new Apfs.Reader.Session(await PartitionSource.LabAsync(good,artifacts),"lab","lab");
        var active=lab.Inspect(lab.Layout.Single());
        var listing=lab.Read(active.Selection.Volumes.Single());
        int stopped=0;
        lab.Error+=_=>Interlocked.Increment(ref stopped);
        char letter=TemporaryLetter();
        var drive=lab.Attach(letter);
        Require(!lab.Failed && drive.IsMounted,"initial idle drive");
        eject.Set();
        Require(SpinWait.SpinUntil(()=>lab.Failed && listing.Faulted && !drive.IsMounted &&
            DriveLetters.Free(letter),8000),"idle helper loss releases mount");
        Reject<IOException>(()=>lab.Attach(letter),"old session cannot reconnect after removal");
        Require(stopped==1,"one notification after loss");
        Console.WriteLine("PASS  idle bridge cancellation, single disconnect signal, stale view rejected and drive released");
    }
}

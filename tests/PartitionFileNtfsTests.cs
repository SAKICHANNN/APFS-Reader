using Apfs.Core;
using Apfs.Device;
using Apfs.Reader;
using System.Security.Cryptography;
using Guard=Apfs.Reader.WorkspaceFileGuard;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void TestPartitionFileNtfs()
    {
        string dir=PrivatePartitionFolder();
        var selected=MockDevice();
        var origin=LabCycleOrigin.Fixture(4);
        const ulong T=FreshTime;
        byte[] data=LabCycle.StartVolume(origin,[new LabCycleRevision(16,2,"sample",[1,2,3],T,T,T,T)])
            .Snapshot(LabCycleStage.Clean);
        using var src=new BufferSource(data);
        string trusted=Convert.ToHexString(SHA256.HashData(data));
        var report=new DiscoveryReport([selected],[]);
        var rigid=PhysicalSourceBinding.Capture(selected,report,src,origin.Volume);
        var away=rigid.Exclude(()=>report);
        string good=Path.Combine(dir,"good.apfsidx"),pin,partial;
        using(var opened=Guard.StageIndexAwayFrom(good,src.Length,away))
        {
            partial=opened.PartialPath;
            using var view=VerifiedSlice.OpenIndexed(src,src.Length,opened.Stream,rigid.Fingerprint,trusted);
            pin=view.IndexSha256!;
            Require(!File.Exists(good) && File.Exists(partial) && pin.Length==64 && opened.Length==224,
                "unpublished index");
            rigid.Revalidate(report,view);
            opened.Publish(pin);
            Require(!opened.CanWrite && opened.CanRead && !File.Exists(partial),"sealed reader");
            rigid.Revalidate(report,view);
            Reject<NotSupportedException>(()=>opened.Write([1]),"no changes after publication");
            Reject<IOException>(()=>{using var overlap=Guard.OpenIndexAwayFrom(good,src.Length,away);},"exclusive lease");
        }
        Require(File.Exists(good) && Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(good)))==pin,
            "independent post-close digest");
        using(var opened=Guard.OpenIndexAwayFrom(good,src.Length,away))
        {
            Require(!opened.CanWrite && opened.CanRead && opened.Length==224,"read-only reopen");
            using var view=VerifiedSlice.Restore(src,src.Length,opened.Stream,rigid.Fingerprint,pin,trusted);
            rigid.Revalidate(report,view);
            Reject<NotSupportedException>(()=>opened.SetLength(0),"cannot truncate restarted index");
            Reject<IOException>(()=>VerifiedSlice.Restore(src,src.Length,opened.Stream,rigid.Fingerprint,new string('A',64)),
                "cannot use untrusted digest");
        }
        Reject<IOException>(()=>{using var exists=Guard.StageIndexAwayFrom(good,src.Length,away);},"no overwrite");
        foreach(string bad in new[]{"digest","disconnect","cancel","collision"})
        {
            string name=Path.Combine(dir,bad+".apfsidx");
            report=new([selected],[]);
            using(var opened=Guard.StageIndexAwayFrom(name,src.Length,away))
            {
                partial=opened.PartialPath;
                using var view=VerifiedSlice.OpenIndexed(src,src.Length,opened.Stream,rigid.Fingerprint,trusted);
                if(bad=="digest")Reject<InvalidDataException>(()=>opened.Publish(new string('F',64)),"wrong expected digest");
                if(bad=="disconnect")
                {
                    report=new([],[]);
                    Reject<IOException>(()=>opened.Publish(pin),"source not present");
                }
                if(bad=="cancel")Reject<OperationCanceledException>(()=>opened.Publish(pin,new(true)),"cancel publication");
                if(bad=="collision")
                {
                    using(var marker=new FileStream(name,FileMode.CreateNew,FileAccess.Write,FileShare.None))marker.WriteByte(87);
                    Reject<IOException>(()=>opened.Publish(pin),"late destination collision");
                }
                Reject<InvalidOperationException>(()=>opened.Publish(pin),"failed publication is terminal");
            }
            Require(File.Exists(partial) && new FileInfo(partial).Length==224 &&
                (bad=="collision"?File.ReadAllBytes(name) is [87]:!File.Exists(name)),"retain failed "+bad);
        }
        Require(Directory.GetFiles(dir).Length==6 && Convert.ToHexString(SHA256.HashData(data))==trusted &&
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(good)))==pin,"partition and valid index unchanged");
        Console.WriteLine("PASS  paired real NTFS index create, seal, restore, mismatch, lost source, cancel and collision");
    }

    static Target MockDevice()=>new(65534,1,"synthetic","USB",512,32<<20,1<<20,4<<20,Guid.NewGuid(),Guid.NewGuid())
        {HardwareToken=Discovery.Token("fixture","synthetic")};

    static string PrivatePartitionFolder()
    {
        string repo=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() && DriverLabLocation.Allowed(repo,dedicated:true),
            "dedicated partition tests only");
        string scratch=Path.Combine(repo,"artifacts","scratch");
        for(var p=new DirectoryInfo(scratch);p!=null;p=p.Parent)
            Require(p.Exists && (p.Attributes&FileAttributes.ReparsePoint)==0,"local scratch ancestry");
        string dir=Path.Combine(scratch,"partition-"+Guid.NewGuid().ToString("N"));
        Require(!Directory.Exists(dir) && !File.Exists(dir),"fresh directory");
        var path=Directory.CreateDirectory(dir);
        Require((path.Attributes&FileAttributes.ReparsePoint)==0 && !path.EnumerateFileSystemInfos().Any(),"empty test directory");
        Console.WriteLine("PARTITION  "+path.Name);
        return path.FullName;
    }
}

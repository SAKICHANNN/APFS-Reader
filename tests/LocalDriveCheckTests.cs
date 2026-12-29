using System.Text;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LocalDriveCheckTests(string root)
    {
        int before=count;
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline checkout only");
        using var art=new InputPath(Path.GetFullPath(root));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(root,"scratch")).FullName);
        string folder=Directory.CreateDirectory(Path.Combine(scratch.Folder,"checks-"+Guid.NewGuid().ToString("N"))).FullName;
        using var pin=new InputPath(folder);
        string workspace=Path.Combine(folder,"My private album 🌍.apfswork");
        string other=Path.Combine(folder,"elsewhere",Path.GetFileName(workspace));
        var profile=new LocalDriveChecks(folder);
        string dir=Path.Combine(folder,LocalDriveChecks.Folder);
        var start=new DriveStatus
        {
            SessionId=Guid.NewGuid(),HostPid=11,StartedUtc=DateTimeOffset.UtcNow,Letter='R',LocalDrive=true,
            SourceKind="image",SourceName=Path.GetFileName(LocalDrives.StarterPath(workspace)),VolumeName="My label",
            VolumeSerialNumber=12,ContainerId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),
            VolumeXid=1,Partition=1,Checkpoint=1,ReadOnly=false,WorkspaceName=Path.GetFileName(workspace),
            Capacity=4<<20,WorkspaceBytes=4096,WorkspaceFreeBytes=16L<<30
        };
        string a=new('A',64),b=new('B',64),c=new('C',64),d=new('D',64);
        DriveStatus End(long n,string sha)=>start with
        {
            WorkspaceBytes=4096+n*16384,WorkspaceGeneration=n,WorkspaceSha256=sha
        };
        var second=End(1,b);
        var third=End(2,c);
        var resume=second with{WorkspaceSha256=null};
        var cancelled=new CancellationToken(true);
        Require(profile.Recall(workspace)==null && !Directory.Exists(dir),"reading a missing store creates nothing");
        Reject<IOException>(()=>profile.Recall(workspace+":stream"),"no stream path");
        Reject<IOException>(()=>new LocalDriveChecks("").Recall(workspace),"no working directory fallback");
        Reject<OperationCanceledException>(()=>profile.Remember(workspace,a,start,second,cancelled),"cancel before create");
        foreach(var invalid in new[]{second with{LocalDrive=false},second with{ReadOnly=true},second with{Errors=1},
            second with{NeedsAttention=true},second with{SessionId=Guid.NewGuid()},second with{VolumeId=Guid.NewGuid()},
            second with{WorkspaceSha256=null},second with{WorkspaceSha256=a},second with{WorkspaceName="another.apfswork"},
            second with{WorkspaceBytes=4096},second with{RecoveredTailBytes=4096},End(0,b)})
            Reject<InvalidOperationException>(()=>profile.Remember(workspace,a,start,invalid),"invalid final local status");
        Reject<InvalidOperationException>(()=>profile.Remember(workspace,a,second,third),"not an opening status");
        Reject<InvalidOperationException>(()=>profile.Remember(workspace,new string('0',64),start,second),"invalid opening");
        Require(!Directory.Exists(dir),"rejected sessions never create the store");

        profile.Remember(workspace,a,start,End(0,a));
        string[] Names()=>Directory.GetFiles(dir).Order(StringComparer.Ordinal).ToArray();
        var first=Names().Single();
        byte[] baseline=File.ReadAllBytes(first);
        Require(baseline.Length==192 && ImageWorkspaceReceipt.Load(first).WorkspaceSha256==a &&
            profile.Recall(workspace)?.WorkspaceSha256==a && profile.Recall(other)==null &&
            !Path.GetFileName(first).Contains("album") && !Encoding.ASCII.GetString(baseline).Contains("label"),
            "ordinary path-free check, exact workspace key");
        profile.Remember(workspace,a,start,End(0,a));
        Require(Names().Length==1,"unchanged revision reuses its check");
        profile.Remember(workspace,a,start,second);
        profile.Remember(workspace,b,resume,third);
        string[] names=Names();
        Require(names.Length==3 && profile.Recall(workspace)?.WorkspaceSha256==c &&
            File.ReadAllBytes(first).SequenceEqual(baseline),"append without replacing earlier checks");
        Reject<InvalidDataException>(()=>profile.Remember(workspace,a,start,second),"stale manager");
        Reject<InvalidDataException>(()=>profile.Remember(workspace,c,third with{WorkspaceSha256=null},End(3,a)),
            "old digest cannot be reintroduced");
        Reject<OperationCanceledException>(()=>profile.Recall(workspace,cancelled),"cancel read");
        Require(Names().Length==3 && !File.Exists(workspace) && !Directory.Exists(Path.GetDirectoryName(other)),
            "no workspace open or path creation");

        void Broken(string test,params (int Name,int Data)[] layout)
        {
            string path=Path.Combine(folder,test);
            string target=Directory.CreateDirectory(Path.Combine(path,LocalDriveChecks.Folder)).FullName;
            foreach(var (name,data) in layout)
            {
                using var file=new FileStream(Path.Combine(target,Path.GetFileName(names[name])),FileMode.CreateNew);
                if(data>=0)file.Write(File.ReadAllBytes(names[data]));
                else file.Write(baseline,0,baseline.Length-1);
            }
            var cache=new LocalDriveChecks(path);
            Reject<InvalidDataException>(()=>cache.Recall(workspace),test+" no fallback");
            Reject<InvalidDataException>(()=>cache.Remember(workspace,c,third with{WorkspaceSha256=null},End(3,d)),
                test+" no append");
            Require(Directory.GetFiles(target).Length==layout.Length,test+" intact");
        }
        Broken("gap",(0,0),(2,2));
        Broken("swapped",(0,1),(1,0),(2,2));
        Broken("short",(0,0),(1,1),(2,-1));
        Broken("duplicate",(0,0),(1,0));

        // Two competing saves may also encounter an exclusive read. Either
        // refusal leaves the winner as the only successor of the same tip.
        bool Compete(string digest)
        {
            try{profile.Remember(workspace,c,third with{WorkspaceSha256=null},End(3,digest));return true;}
            catch(Exception e) when(e is IOException or InvalidDataException){return false;}
        }
        string e=new('E',64);
        var results=Task.WhenAll(Task.Run(()=>Compete(d)),Task.Run(()=>Compete(e))).GetAwaiter().GetResult();
        Require(results[0]!=results[1] && profile.Recall(workspace)?.WorkspaceSha256==(results[0]?d:e) &&
            Directory.GetFiles(dir,"*.apfscheck").Length==4,"exactly one next check");
        Console.WriteLine($"PASS  {count-before} isolated local check tests");
    }
}

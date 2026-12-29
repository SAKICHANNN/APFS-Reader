using Apfs.Core;
using Apfs.Mount;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    [DllImport("kernel32.dll",EntryPoint="CreateDirectoryW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool CreateOutcomeDirectory(string path,nint security);

    // A successful queue call is not a successful copy. Retain both the per-item
    // HRESULT and the aggregate result, even when PerformOperations failed.
    static bool ShellOutcomeMatches(string log,long denials,byte[]? expected,byte[]? actual)
    {
        var fields=log.Trim().Split(' ');
        if(fields is not ["OUTCOME","1","1",_,_,"00000000","0" or "1","0" or "1","1",_,_])return false;
        static bool Hex(string x,out int value)=>int.TryParse(x,NumberStyles.AllowHexSpecifier,
            CultureInfo.InvariantCulture,out value) && x.Length==8;
        if(!Hex(fields[3],out int post) || !Hex(fields[4],out int perform) ||
            !Hex(fields[9],out int before) || !Hex(fields[10],out int after) || ((before|after)&2)!=0)return false;
        if(expected!=null)
            return post==0 && perform==0 && fields[6]=="0" && fields[7]=="1" &&
                actual!=null && actual.AsSpan().SequenceEqual(expected);
        // Do not count cancellation, a missing source or a generic failure as
        // a confirmed policy denial. Require Windows ERROR_FILE_CORRUPT (1392).
        const int corrupt=unchecked((int)0x80070570);
        return post<0 && (post==corrupt || perform==corrupt) && (perform<0 || fields[6]=="1") &&
            fields[7]=="0" && actual==null && denials>0;
    }

    public static void ShellOutcomeChecks()
    {
        const string copied="OUTCOME 1 1 00000000 00000000 00000000 0 1 1 00000001 00000001";
        const string denied="OUTCOME 1 1 80070570 80070570 00000000 1 0 1 00000001 00000001";
        Require(ShellOutcomeMatches(copied,0,[1,2],[1,2]) && ShellOutcomeMatches(denied,1,null,null),
            "complete and denied outcomes");
        Require(!ShellOutcomeMatches(copied,0,[1,2],[1,3]) && !ShellOutcomeMatches(copied,0,[1],null) &&
            !ShellOutcomeMatches(copied.Replace("0 1 1 ","1 1 1 "),0,[1],[1]) &&
            !ShellOutcomeMatches(copied.Replace("OUTCOME 1 1","OUTCOME 1 0"),0,[1],[1]) &&
            !ShellOutcomeMatches(copied.Replace("00000001","00000002"),0,[1],[1]) &&
            !ShellOutcomeMatches(copied,1,null,[]) && !ShellOutcomeMatches(denied,1,null,[]) &&
            !ShellOutcomeMatches(denied,0,null,null) && !ShellOutcomeMatches(denied.Replace("80070570","80070005"),1,null,null) &&
            !ShellOutcomeMatches(denied.Replace("80070570 80070570","00000000 80070570"),1,null,null) &&
            !ShellOutcomeMatches(denied+denied,1,null,null),"reject stale, missing, aborted, overwritten or misleading outcomes");
        Console.WriteLine("PASS  in-memory Shell outcome checks, including empty output on denial");
    }

    public static async Task ShellCopyOutcomes(string root)
    {
        ShellOutcomeChecks();
        string artifacts=Path.GetFullPath(root);
        Require(artifacts==Path.GetFullPath("artifacts") && Path.IsPathFullyQualified(artifacts) &&
            !artifacts.StartsWith(@"\\",StringComparison.Ordinal) &&
            new DriveInfo(Path.GetPathRoot(artifacts)!) is {DriveType:DriveType.Fixed,DriveFormat:"NTFS"},
            "fixed local NTFS workspace only");
        var pins=new Stack<SafeFileHandle>();
        void Pin(string path)=>pins.Push(WindowsInput.Open(path,true,exact:true)!);
        string Fresh(string parent,string name)
        {
            var path=Path.Combine(parent,name);
            Require(path.Length<220 && CreateOutcomeDirectory(path,0),"exclusive new outcome directory");
            Pin(path);
            Require(!Directory.EnumerateFileSystemEntries(path).Any(),"empty pinned outcome directory");
            return path;
        }
        static byte[] Bytes(string path,long limit)
        {
            using var handle=WindowsInput.Open(path,false,exact:true)!;
            long size=WindowsInput.Stamp(handle,false).Length;
            Require(size<=limit,"bounded regular file");
            var bytes=new byte[checked((int)size)];
            for(int at=0;at<bytes.Length;)
            {
                int n=RandomAccess.Read(handle,bytes.AsSpan(at),at);
                Require(n>0,"complete file");
                at+=n;
            }
            return bytes;
        }
        BufferSource Sample(string name,string hash)
        {
            var bytes=Bytes(Path.Combine(artifacts,"sample",name+".apfs"),16<<20);
            Require(Convert.ToHexString(SHA256.HashData(bytes))==hash,"pinned synthetic "+name);
            return new(bytes);
        }
        try
        {
            var ancestors=new Stack<string>();
            for(string? dir=artifacts;dir!=null;dir=Path.GetDirectoryName(dir))ancestors.Push(dir);
            foreach(string path in ancestors)Pin(path);
            Pin(Path.Combine(artifacts,"sample"));
            Pin(Path.Combine(artifacts,"shell-lab"));
            string exe=Path.Combine(artifacts,"shell-lab","ShellProbe.exe");
            using var binary=WindowsInput.Open(exe,false,exact:true)!;
            _=WindowsInput.Stamp(binary,false);
            using var identity=Sample("IdentityWarnings","51395429E282DE3553735F0C9B3129300012A6E47080A1941D560DEFEEAEF4B8");
            using var conflict=Sample("AllocationConflicts","3A4A62D3C64133FD8506B527B2C30AD62C594ECA0DD4FC2D3A04A61CDAB05B84");
            var tree=Open(identity);
            var view=new Container(conflict).OpenBest();
            var limited=view.Read(view.Volumes.Single());
            var review=view.CheckSpace(limited);
            var normal=tree.Find(@"正常\可读.txt")!;
            var notice=tree.Find("待核对.txt")!;
            var ambiguous=tree.Find("冲突甲.txt")!;
            var blocked=limited.Find("欢迎使用.txt")!;
            Require(tree.Partial && normal is {Readable:true,IdentityNotice:null,Length:15} &&
                notice is {Readable:true,IdentityNotice:not null,Length:12} &&
                ambiguous is {Kind:EntryKind.Ambiguous,Readable:false,Length:0} &&
                review.BlockedFiles==4 && limited.Partial &&
                blocked is {Readable:false,Allocation:AllocationCheck.Conflict,Length:>0},"four known item classes");

            string run=Fresh(artifacts,Guid.NewGuid().ToString("N"));
            Console.WriteLine("Shell output retained in "+run);
            var observations=new List<(string Key,string Dir,Entry Source,byte[]? Expected,string Log,long Denials)>();
            async Task Observe(DriveMount drive,Catalog catalog,string key,Entry entry)
            {
                var expected=entry.Readable?Contents(catalog,entry.Path):null;
                string dir=Fresh(run,key);
                var start=new ProcessStartInfo(exe)
                {
                    CreateNoWindow=true,UseShellExecute=false,WorkingDirectory=dir,
                    RedirectStandardOutput=true,RedirectStandardError=true
                };
                start.ArgumentList.Add("--outcome");
                start.ArgumentList.Add(drive.Letter.ToString());
                start.ArgumentList.Add(drive.Serial.ToString(CultureInfo.InvariantCulture));
                start.ArgumentList.Add(key);
                drive.Check();
                long before=drive.Counters.DeniedDataRequests;
                using var client=Process.Start(start)??throw new IOException("Shell outcome probe not launched");
                var stdout=client.StandardOutput.ReadToEndAsync();
                var stderr=client.StandardError.ReadToEndAsync();
                using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
                try{await client.WaitForExitAsync(deadline.Token);}
                catch(OperationCanceledException)
                {
                    if(!client.HasExited){client.Kill();await client.WaitForExitAsync();}
                    throw new TimeoutException("Test-only Shell outcome probe timed out");
                }
                string log=await stdout,errors=await stderr;
                long denials=drive.Counters.DeniedDataRequests-before;
                Console.WriteLine($"{key} deniedCallbacks={denials} {log.Trim()} {errors.Trim()}");
                Require(client.ExitCode==0 && errors.Length==0,"probe completed for "+key);
                drive.Check();
                Require(!catalog.Faulted && drive.Counters.Errors==0,"source remained available");
                observations.Add((key,dir,entry,expected,log,denials));
            }
            char letter=TemporaryLetter();
            using(var drive=DriveMount.Start(tree,letter,true))
            {
                await Observe(drive,tree,"normal",normal);
                await Observe(drive,tree,"notice",notice);
                await Observe(drive,tree,"ambiguous",ambiguous);
            }
            Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"identity mount released");
            using(var drive=DriveMount.Start(limited,letter,true))await Observe(drive,limited,"allocation",blocked);
            Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"allocation mount released");
            bool passed=observations.Count==4 && Directory.GetFileSystemEntries(run).Length==4;
            foreach(var test in observations)
            {
                var names=Directory.GetFileSystemEntries(test.Dir);
                string expectedPath=Path.Combine(test.Dir,test.Source.Name);
                bool exact=names.Length==1 && names[0]==expectedPath;
                var actual=exact && test.Expected!=null?Bytes(expectedPath,4096):null;
                bool match=(test.Expected==null?names.Length==0:exact) &&
                    ShellOutcomeMatches(test.Log,test.Denials,test.Expected,actual);
                Console.WriteLine($"{test.Key} outputs={names.Length} bytes={actual?.Length} nameNotice={test.Source.IdentityNotice!=null} verified={match}");
                passed&=match;
            }
            Require(passed,"Shell outcomes require exact bytes or confirmed refusal with no destination");
        }
        finally{while(pins.TryPop(out var pin))pin.Dispose();}
    }
}

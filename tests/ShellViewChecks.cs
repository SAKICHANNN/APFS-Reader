using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Apfs.Tests;

internal static partial class Suite
{
    // ViewProbe writes fixed ASCII records to the two pipes using WriteFile.
    // Compare the entire record including LF, rejecting duplicates and extra output.
    const string ViewResult="""{"type":"explorerView","hidden":true,"entries":3,"files":2,"folders":1,"fileBytes":169,"ascending":true,"descending":true,"selections":3,"refreshed":true,"demoRechecked":true,"persistViewState":false}"""+"\n";
    const string ViewRefusal="ViewProbe: wrong demo identity 0x80004005\n";

    static async Task RunViewProbe(string exe,string run,DriveMount drive,uint serial)
    {
        bool reject=serial!=drive.Serial;
        var start=new ProcessStartInfo(exe)
        {
            UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,WorkingDirectory=run,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        start.ArgumentList.Add(drive.Role==MountRole.Single?"--demo-single":"--demo-current");
        start.ArgumentList.Add(drive.Letter.ToString());
        start.ArgumentList.Add(serial.ToString(CultureInfo.InvariantCulture));
        Console.WriteLine($"ViewProbe {drive.Role} {drive.Letter}: reject={reject} run={Path.GetFileName(run)}");
        Require(!Directory.EnumerateFileSystemEntries(run).Any(),"empty view workspace before launch");
        using var child=Process.Start(start)??throw new IOException("ViewProbe did not start");
        try
        {
            child.StandardInput.Close();
            byte[] output=new byte[1024],errors=new byte[1024];
            var stdout=child.StandardOutput.BaseStream.ReadAtLeastAsync(output,output.Length,false).AsTask();
            var stderr=child.StandardError.BaseStream.ReadAtLeastAsync(errors,errors.Length,false).AsTask();
            await Task.WhenAll(child.WaitForExitAsync(),stdout,stderr).WaitAsync(TimeSpan.FromSeconds(90));
            int n=await stdout,m=await stderr;
            Console.WriteLine($"ViewProbe exited={child.HasExited} code={child.ExitCode} stdoutBytes={n} stderrBytes={m}");
            if(m!=0)Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(Encoding.ASCII.GetString(errors,0,m)));
            Require(child.HasExited && child.ExitCode==(reject?1:0) &&
                output.AsSpan(0,n).SequenceEqual(Encoding.ASCII.GetBytes(reject?"":ViewResult)) &&
                errors.AsSpan(0,m).SequenceEqual(Encoding.ASCII.GetBytes(reject?ViewRefusal:"")),
                reject?"expected wrong demo identity before Shell initialization":"unexpected view evidence");
            if(!reject)Console.Write(Encoding.ASCII.GetString(output,0,n));
        }
        finally
        {
            // Only this Process instance, never another process or an entire tree.
            if(!child.HasExited)
            {
                try{child.Kill(entireProcessTree:false);}
                catch(InvalidOperationException) when(child.HasExited){}
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            Require(!Directory.EnumerateFileSystemEntries(run).Any(),"view workspace changed");
        }
    }

    public static async Task ShellViewChecks(string root)
    {
        string artifacts=Path.GetFullPath("artifacts"),project=Path.GetDirectoryName(artifacts)!;
        Require(root=="artifacts" && !artifacts.StartsWith(@"\\",StringComparison.Ordinal) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(project,"tests","bin")+'\\',StringComparison.OrdinalIgnoreCase) &&
            new DriveInfo(Path.GetPathRoot(artifacts)!) is {DriveType:DriveType.Fixed,DriveFormat:"NTFS"},
            "run the local tests build from its own project root on fixed NTFS");
        var pins=new Stack<SafeFileHandle>();
        void Pin(string path)=>pins.Push(WindowsInput.Open(path,true,exact:true)!);
        static byte[] ReadPinned(SafeFileHandle file,long size)
        {
            Require(size is >0 and <=16<<20,"bounded local test file");
            byte[] bytes=new byte[checked((int)size)];
            for(int at=0;at<bytes.Length;)
            {
                int n=RandomAccess.Read(file,bytes.AsSpan(at),at);
                Require(n>0,"complete test file");
                at+=n;
            }
            return bytes;
        }
        static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
        try
        {
            var ancestors=new Stack<string>();
            for(string? path=artifacts;path!=null;path=Path.GetDirectoryName(path))ancestors.Push(path);
            foreach(string path in ancestors)Pin(path);
            Pin(Path.Combine(artifacts,"sample"));
            Pin(Path.Combine(artifacts,"view-lab"));
            string exe=Path.Combine(artifacts,"view-lab","ViewProbe.exe");
            using var binary=WindowsInput.Open(exe,false,exact:true)!;
            var build=WindowsInput.Stamp(binary,false);
            using var sample=WindowsInput.Open(Path.Combine(artifacts,"sample","DemoTimeline.apfs"),false,exact:true)!;
            var source=WindowsInput.Stamp(sample,false);
            const string expected="f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7";
            Require(source.Length==4194304,"exact demo size");
            var demo=ReadPinned(sample,source.Length);
            Require(Hash(demo)==expected,"fixed synthetic DemoTimeline only");
            Console.WriteLine("ViewProbe.exe SHA256 "+Hash(ReadPinned(binary,build.Length)));
            string parent=Path.Combine(artifacts,"view-check");
            if(!WindowsInput.RequireLocal(parent,true,true,allowAbsent:true))
                Require(CreateOutcomeDirectory(parent,0),"create view-check");
            Pin(parent);
            using var session=new Session(new BufferSource(demo),"example","example");
            var view=session.Inspect(session.Layout.Single());
            var tree=session.Read(view.Selection.Volumes.Single());
            var pair=session.CompareVersions(16);
            var letters=DriveLetters.Choices().Where(c=>c!=char.ToUpperInvariant(artifacts[0])).Take(2).ToArray();
            Require(letters.Length==2 && letters[0]!=letters[1],"two distinct free test letters");
            foreach(bool paired in new[]{false,true})
            {
                using var mounts=paired?session.AttachBoth(pair,letters[0],letters[1],true):session.Attach(letters[0]);
                var drive=mounts.Current;
                void Check()
                {
                    Require(!session.Failed && ReferenceEquals(session.Mount,mounts) && mounts.Ready &&
                        drive.Letter==letters[0] && !mounts.ResourceStreams && session.ReviewStillApplies(pair) &&
                        (paired?drive.Role==MountRole.Current && mounts.Reference is {Role:MountRole.Reference} other &&
                            other.Letter==letters[1] && ReferenceEquals(mounts.Comparison,pair):
                            drive.Role==MountRole.Single && mounts.Reference==null),"expected demo mounts");
                    tree.Verify();
                    if(paired)pair.ReferenceTree.Verify();
                    Require(WindowsInput.Stamp(binary,false)==build && WindowsInput.Stamp(sample,false)==source &&
                        Hash(demo)==expected,"stable probe and demo");
                    mounts.Check();
                }
                try
                {
                    // A syntactically valid serial reaches Demo::volume before CoInitializeEx.
                    uint wrong=Enumerable.Range(1,3).Select(i=>(uint)i).First(i=>i!=drive.Serial && i!=mounts.Reference?.Serial);
                    foreach(uint serial in new[]{wrong,drive.Serial})
                    {
                        string run=Path.Combine(parent,Guid.NewGuid().ToString("N"));
                        Require(run.Length<220 && CreateOutcomeDirectory(run,0),"exclusive view workspace");
                        Pin(run);
                        Check();
                        await RunViewProbe(exe,run,drive,serial);
                        Check();
                    }
                }
                finally
                {
                    foreach(var item in new[]{drive,mounts.Reference})
                    {
                        if(item==null)continue;
                        var c=item.Counters;
                        var a=c.Activity;
                        Console.WriteLine($"{item.Role} total reads={c.Reads} bytes={c.BytesRead} errors={c.Errors} "+
                            $"denied={c.DeniedDataRequests} active={a.ActiveReads} open={a.OpenReadHandles}");
                    }
                    session.Unmount();
                    bool Free()=>DriveLetters.Free(letters[0]) && (!paired || DriveLetters.Free(letters[1]));
                    var wait=Stopwatch.StartNew();
                    while(!Free() && wait.Elapsed<TimeSpan.FromSeconds(5))await Task.Delay(50);
                    Require(session.Mount==null && !mounts.IsMounted && Free(),"view mount teardown or letter reuse");
                    Console.WriteLine($"ViewProbe released {mounts.Letters}");
                }
                foreach(var item in new[]{drive,mounts.Reference})
                    Require(item==null || item.Counters is {Errors:0,DeniedDataRequests:0},"view mount errors or denials");
            }
            Require(!session.Failed && Hash(ReadPinned(sample,source.Length))==expected,"demo still intact");
            Console.WriteLine("PASS  hidden synthetic Shell view, single and paired current, two identity refusals");
        }
        finally{while(pins.TryPop(out var pin))pin.Dispose();}
    }
}

using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WindowsAppDriveTests(string root)
    {
        const string pin="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
        const string journal=@"旅行手记\海岸日记.txt";
        root=Path.GetFullPath(root);
        string fixture=Path.Combine(root,"sample","DemoTimeline.apfs");
        string script=Path.GetFullPath(Path.Combine(root,"..","tools","check-app-drive.py"));
        string cwd=Path.Combine(root,"scratch","app-"+Guid.NewGuid().ToString("N"));
        for(var d=new DirectoryInfo(cwd);d!=null;d=d.Parent)
            Require(!d.Exists || (d.Attributes&FileAttributes.ReparsePoint)==0,"no redirected client directory");
        Directory.CreateDirectory(cwd);
        byte[] bytes=File.ReadAllBytes(fixture);
        Require(Convert.ToHexString(SHA256.HashData(bytes))==pin,"pinned synthetic image only");
        using var current=new Session(new BufferSource(bytes),"demo","in memory");
        using var previous=new Session(new BufferSource(bytes),"demo","in memory");
        static Catalog Read(Session s)=>s.Read(s.Inspect(s.Layout.Single()).Selection.Volumes.Single());
        var tree=Read(current);
        Read(previous);
        var earlier=previous.OpenReference(previous.CompareVersions(16));
        string before=tree.ComputeHash(tree.Find(journal)!);
        string after=earlier.ComputeHash(earlier.Find(journal)!);
        Require(before!=after,"same journal name and object ID with distinct versions");
        var expected=tree.Root.Descendants().ToDictionary(
            e=>e.Path.TrimStart('\\').Replace('\\','/')+(e.IsFolder?"/":""),
            e=>e.IsFolder?null:Contents(tree,e.Path),StringComparer.Ordinal);
        Require(expected.Count==15,"four folders and eleven files");

        char letter=TemporaryLetter();
        Console.WriteLine($"Windows app client on {letter}: WinFsp {MountRuntime.Version}");
        byte[] archive;
        try
        {
            using var first=current.Attach(letter);
            first.Check();
            string path=first.Root+@"读取测试\分段数据.bin";
            // Request write access to an existing file only. No create, truncate or write.
            using(var probe=OpenMetadata(path,0xC0000000,7,0,3,0,0))
            {
                int error=Marshal.GetLastPInvokeError();
                Require(probe.IsInvalid && error is 5 or 19,"read/write open must be refused, error "+error);
                Console.WriteLine("PASS  OPEN_EXISTING read/write refused, error "+error);
            }
            var start=new ProcessStartInfo("python.exe")
            {
                WorkingDirectory=cwd,UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
            };
            foreach(string arg in new[]{"-I","-B","-u","-X","utf8",script,letter.ToString(),
                first.Current.Serial.ToString(CultureInfo.InvariantCulture)})start.ArgumentList.Add(arg);
            using var client=Process.Start(start)??throw new IOException("Python client did not start.");
            var errors=client.StandardError.ReadToEndAsync();
            string Next()=>client.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20))
                .GetAwaiter().GetResult()??throw new IOException("Unexpected end of client output.");
            try
            {
                Require(Next()=="locked","client entered exclusive range lock");
                using(var exclusive=OpenMetadata(path,0x80000000,0,0,3,0,0))
                {
                    int error=Marshal.GetLastPInvokeError();
                    Require(exclusive.IsInvalid && error==32,"incompatible share must return ERROR_SHARING_VIOLATION, got "+error);
                }
                using(var shared=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite))
                {
                    byte[] data=new byte[7],want=expected["读取测试/分段数据.bin"]!;
                    bool Matches(int offset)=>RandomAccess.Read(shared,data,offset)==7 &&
                        data.AsSpan().SequenceEqual(want.AsSpan(offset,7));
                    Require(Matches(4086) && Matches(4100),"both adjacent ranges remain readable");
                    bool denied=false;
                    try{_ = RandomAccess.Read(shared,data,4093);}
                    catch(IOException ex)when((ex.HResult&0xffff)==33){denied=true;}
                    Require(denied,"exclusive byte range must return ERROR_LOCK_VIOLATION");
                    client.StandardInput.WriteLine("unlock");
                    Require(Next()=="unlocked" && Matches(4093),"same handle can read after unlock");
                }
                Console.WriteLine("PASS  cross-process seek, EOF, case alias, sharing and range lock across extent boundary");
                client.StandardInput.WriteLine("archive");
                archive=Convert.FromBase64String(Next());
                first.Check();
                Require(first.Counters.Reads>0 && first.Counters.Errors==0,"client read callbacks before interruption");
                tree.Invalidate(new IOException("simulated source disconnect"));
                Require(SpinWait.SpinUntil(()=>current.Failed && current.Mount==null && !first.IsMounted &&
                    DriveLetters.Free(letter),6000),"revocation with external handle still open");
                using var second=previous.Attach(letter,true);
                second.Check();
                client.StandardInput.WriteLine(second.Current.Serial.ToString(CultureInfo.InvariantCulture));
                Require(Next().Equals(after,StringComparison.OrdinalIgnoreCase),"fresh open reads replacement journal");
                string stale=Next();
                Console.WriteLine("Old raw handle after simulated removal and letter reuse: "+stale);
                Require(stale.StartsWith("denied ",StringComparison.Ordinal) ||
                    stale.Equals("cached "+before,StringComparison.OrdinalIgnoreCase),"old handle crossed volume identity");
                Require(client.WaitForExit(10000) && client.ExitCode==0,"client exited normally");
                second.Check();
                Require(second.Counters.Errors==0 && second.Counters.Reads>0,"replacement remained usable");
            }
            finally
            {
                if(!client.HasExited){client.Kill();client.WaitForExit(5000);}
                if(client.HasExited)Console.Error.Write(errors.GetAwaiter().GetResult());
            }
        }
        finally
        {
            current.Unmount();
            previous.Unmount();
            Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"app test letter released");
            Console.WriteLine($"Released {letter}:");
        }
        using var zip=new ZipArchive(new MemoryStream(archive),ZipArchiveMode.Read);
        foreach(var item in zip.Entries)
        {
            Require(expected.Remove(item.FullName,out var contents),"duplicate or unknown ZIP entry "+item.FullName);
            using var input=item.Open();
            using var actual=new MemoryStream();
            input.CopyTo(actual);
            Require(actual.ToArray().AsSpan().SequenceEqual(contents??[]),"ZIP content "+item.FullName);
        }
        Require(expected.Count==0 && Digest(fixture)==pin && Convert.ToHexString(SHA256.HashData(bytes))==pin,
            "all entries archived, disk and memory fixture unchanged");
        Console.WriteLine("PASS  external ZIP, all 15 Unicode entries checked after release, both fixture hashes unchanged");
    }
}

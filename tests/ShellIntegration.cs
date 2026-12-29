using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Export;
using Apfs.Mount;
using Apfs.Reader;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static async Task ShellCopyCheck(string root)
    {
        var demo=File.ReadAllBytes(Path.Combine(root,"sample","DemoTimeline.apfs"));
        Require(Convert.ToHexStringLower(SHA256.HashData(demo))=="f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7",
            "pinned synthetic example before invoking Shell");
        using var session=new Session(new BufferSource(demo),"example","example");
        var view=session.Inspect(session.Layout.Single());
        session.Read(view.Selection.Volumes.Single());
        var pair=session.CompareVersions(16);
        var letters=DriveLetters.Choices();
        var run=Path.GetFullPath(Path.Combine(root,"shell-check",Guid.NewGuid().ToString("N")));
        for(var folder=new DirectoryInfo(run);folder!=null;folder=folder.Parent)
            Require(!folder.Exists || (folder.Attributes&FileAttributes.ReparsePoint)==0,"isolated output directory");
        Require(!Directory.Exists(run),"new output name");
        Directory.CreateDirectory(Path.Combine(run,"current"));
        Directory.CreateDirectory(Path.Combine(run,"reference"));
        using var volumes=session.AttachBoth(pair,letters[0],letters[1],true);
        var start=new ProcessStartInfo(Path.GetFullPath(Path.Combine(root,"shell-lab","ShellProbe.exe")))
        {
            CreateNoWindow=true,UseShellExecute=false,WorkingDirectory=run,RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(var drive in new[]{volumes.Current,volumes.Reference!})
        {
            start.ArgumentList.Add(drive.Letter.ToString());
            start.ArgumentList.Add(drive.Serial.ToString(CultureInfo.InvariantCulture));
        }
        async Task<bool> Run(bool reject)
        {
            volumes.Check();
            using var client=Process.Start(start)??throw new IOException("Shell test not launched");
            var log=client.StandardOutput.ReadToEndAsync();
            var errors=client.StandardError.ReadToEndAsync();
            using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            try{await client.WaitForExitAsync(stop.Token);}
            catch(OperationCanceledException)
            {
                if(!client.HasExited){client.Kill();await client.WaitForExitAsync();}
                throw new TimeoutException("Timeout in test-only Shell client.");
            }
            string output=await log,err=await errors;
            if(reject)return client.ExitCode==1 && output.Length==0 && err.Contains("wrong demo identity");
            Console.Write(output);Console.Write(err);
            return client.ExitCode==0;
        }
        var original=start.ArgumentList[3];
        start.ArgumentList[3]="0";
        Require(await Run(true) && !Directory.EnumerateFiles(run,"*",SearchOption.AllDirectories).Any(),
            "wrong second serial rejected before first copy");
        start.ArgumentList[3]=original;
        Require(await Run(false),"STA Shell client failed");
        volumes.Check();
        Require(volumes.Counters.Errors==0 && volumes.Reference!.Counters.Errors==0,"no driver callback errors");
        session.Unmount();
        Require(DriveLetters.Free(letters[0]) && DriveLetters.Free(letters[1]),"drive release after Shell copy");
        bool different=false;
        Dictionary<string,string> previous=new(StringComparer.Ordinal);
        foreach(var (catalog,name) in new[]{(pair.CurrentTree,"current"),(pair.ReferenceTree,"reference")})
        {
            var target=Path.Combine(run,name);
            var expected=catalog.Root.Descendants().ToArray();
            string[] actual=Directory.GetFileSystemEntries(target,"*",SearchOption.AllDirectories);
            Require(actual.Length==expected.Length,"shell count after unmount");
            var plain=LocalReview.Preview(catalog,catalog.Root,target);
            var direct=plain.Verify(true,true);
            Require(direct.AllVisibleMatch && direct.Totals.Matches==catalog.Stats.ReadableFiles &&
                direct.Limited==(name=="reference"),"app-level verification of Shell copies after unmount");
            foreach(var e in expected)
            {
                string dest=Path.Combine(target,e.Path.TrimStart('\\'));
                Require(actual.Contains(dest,StringComparer.Ordinal) && (File.GetAttributes(dest)&FileAttributes.ReparsePoint)==0,
                    "preserved display path and type");
                if(e.IsFolder){Require(Directory.Exists(dest),"real folder");continue;}
                string digest=Digest(dest);
                Require(new FileInfo(dest).Length==e.Length && digest.Equals(catalog.ComputeHash(e),StringComparison.OrdinalIgnoreCase),
                    "independent desktop copy hash "+e.ObjectId);
                Require(e.ModifiedUtc.HasValue && File.GetLastWriteTimeUtc(dest)==e.ModifiedUtc.Value,
                    "last modified time of copied file "+e.ObjectId);
                if(previous.TryGetValue(e.Path,out var current) && current!=digest)
                {
                    Require(e.ObjectId==41,"unexpected difference between versions");
                    different=true;
                }
                previous[e.Path]=digest;
            }
        }
        Require(different,"both journal versions copied as distinct data");
        var swapped=LocalReview.Preview(pair.CurrentTree,pair.CurrentTree.Root,Path.Combine(run,"reference")).Verify(true);
        Require(swapped.Totals is {Missing:9,SizeMismatches:1,Matches:3} && !swapped.AllVisibleMatch,
            "selecting the wrong edition never verifies the full set");
        Console.WriteLine($"PASS  all 16 Shell copies read back after unmount, timestamps, negative identity, {count} checks");
    }
}

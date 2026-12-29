using Apfs.Mount;
using Apfs.Reader;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceMountTests(string root,bool project=false)
    {
        var first=Guid.NewGuid();
        var folder=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch","local-drive-"+first.ToString("N"))));
        string filename=Path.Combine(folder.FullName,"本地编辑.apfswork");
        var source=project?Path.GetFullPath(Path.Combine(root,"fixtures","case_sensitive.img")):Session.DemoPath;
        string Digest()=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(source)));
        string original=Digest();
        Require(original==(project?"8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2":
            "F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7"),"pinned workspace vector");
        char letter="TUVWXYZ".First(DriveLetters.Free);
        string? expected=null;
        long generation=0;
        Console.WriteLine("Local workspace receipt "+folder.Name);
        foreach(bool create in new[]{true,false})
        {
            string phase=create?"write":"reopen";
            using var session=project?Session.Image(source):Session.Demo();
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"source allocation");
            string sourceId=session.WorkspaceIdentity();
            using var pin=WorkspaceFileGuard.Open(filename,create);
            using var log=new WorkspaceLog(pin.Stream,sourceId,create);
            var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
            Require(tree.Generation==generation && log.RecoveredTailBytes==0,"clean generation start");
            try
            {
                using var drive=WorkspaceMount.Start(tree,letter);
                drive.Check();
                var check=new ProcessStartInfo("python.exe")
                {
                    CreateNoWindow=true,UseShellExecute=false,RedirectStandardError=true,RedirectStandardOutput=true,
                    ArgumentList={"-I","-B","-X","utf8",Path.GetFullPath(Path.Combine("tools","check-workspace-client.py")),
                        phase,letter.ToString(),drive.Serial.ToString(CultureInfo.InvariantCulture),first.ToString("D")}
                };
                if(project)check.ArgumentList.Add("--public-vector");
                using var process=Process.Start(check)!;
                var output=process.StandardOutput.ReadToEndAsync();
                var error=process.StandardError.ReadToEndAsync();
                if(!process.WaitForExit(60000))throw new IOException("External workspace check timed out.");
                string body=output.GetAwaiter().GetResult(),problem=error.GetAwaiter().GetResult();
                File.WriteAllText(Path.Combine(folder.FullName,phase+".json"),body);
                File.WriteAllText(Path.Combine(folder.FullName,phase+".stderr"),problem);
                if(process.ExitCode!=0)throw new IOException(problem+"\n"+drive.Failure);
                using var result=JsonDocument.Parse(body);
                var files=result.RootElement.GetProperty("files").GetRawText();
                Require(result.RootElement.GetProperty("directory").GetString()=="DriveTest-"+first.ToString("D") &&
                    result.RootElement.GetProperty("folder").GetString()=="资料 · 保存","controlled client location");
                if(create)expected=files;
                Require(files==expected && result.RootElement.GetProperty("phase").GetString()==phase,"independent file readback");
                drive.Check();
                Require(drive.Counters.Errors==0 && drive.Counters.Reads>0,"drive counters");
                if(create)
                {
                    Require(tree.Generation>8 && drive.Counters.BytesWritten>14000,"durable workspace changes");
                    generation=tree.Generation;
                }
                else Require(tree.Generation==generation && drive.Counters.Writes==0,"readback did not write");
                Console.WriteLine($"{phase}  generation {tree.Generation}, {tree.StoredBytes} local bytes, "+
                    $"{drive.Counters.BytesWritten} written, {drive.Counters.BytesRead} read");
                Require(SpinWait.SpinUntil(drive.TryDrain,5000),"independent client closed");
            }
            finally
            {
                Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"local drive released");
                Require(Digest()==original,"unchanged original image");
            }
            if(project && !create)
            {
                Require(session.WorkspaceIdentity()==sourceId && session.ImageCheck!.StoredSha256.Equals(original,
                    StringComparison.OrdinalIgnoreCase),"revalidate exact image and workspace after unmount");
                var output=LabProjection.Export(File.ReadAllBytes(source),tree,sourceId,session.ImageCheck!.StoredSha256);
                var target=Path.Combine(folder.FullName,"projected.apfs");
                using(var stream=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    stream.Write(output);
                    stream.Flush(true);
                }
                VerifyProjectedDrive(target,first,expected!,letter);
                Require(tree.Generation==generation && Digest()==original && !tree.Failed,"export left inputs intact");
                Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target)))==
                    Convert.ToHexString(SHA256.HashData(output)),"unchanged APFS result");
            }
        }
        Console.WriteLine("PASS  WinFsp workspace, application writes, replacements, cleanup, reopen and immutable source");
    }

    // A completely new read-only session has no workspace file or overlay.
    static void VerifyProjectedDrive(string target,Guid id,string expected,char letter)
    {
        using var session=Session.Image(target);
        var review=session.Inspect(session.Layout.Single());
        var tree=session.Read(review.Selection.Volumes.Single());
        Require(tree.Volume.Xid==5 && !tree.Historical && !tree.Partial &&
            session.CheckSpace() is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} &&
            tree.Allocations is {Complete:true,Conflicts:0,Unchecked:0},"new APFS checkpoint and allocations");
        var parent=tree.Root.Children.Single(e=>e.OriginalName=="DriveTest-"+id.ToString("D"));
        var folder=parent.Children.Single();
        using var document=JsonDocument.Parse(expected);
        Require(folder.OriginalName=="资料 · 保存" && folder.Children.Count==3 &&
            document.RootElement.EnumerateObject().Count()==3,"new directory, no deleted files");
        using(var mounted=session.Attach(letter))
        {
            mounted.Check();
            var directory=Path.Combine(letter+@":\",parent.Name,folder.Name);
            var names=Directory.EnumerateFiles(directory).Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
            foreach(var pair in document.RootElement.EnumerateObject())
            {
                var entry=folder.Children.Single(e=>e.OriginalName==pair.Name);
                var length=pair.Value.GetProperty("length").GetInt64();
                var digest=pair.Value.GetProperty("sha256").GetString()!;
                Require(length is >0 and <1048576 && names.Remove(entry.Name) && entry.Readable && entry.Length==length &&
                    tree.ComputeHash(entry).Equals(digest,StringComparison.OrdinalIgnoreCase),"APFS digest "+entry.Name);
                mounted.Check();
                var bytes=File.ReadAllBytes(Path.Combine(directory,entry.Name));
                Require(bytes.Length==length && digest.Equals(Convert.ToHexString(SHA256.HashData(bytes)),
                    StringComparison.OrdinalIgnoreCase),"WinFsp remount "+entry.Name);
            }
            mounted.Check();
            Require(names.Count==0 && mounted.Counters.Reads>=3 && mounted.Counters.Errors==0,"fresh Windows reads");
        }
        Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"fresh read-only drive released");
        Console.WriteLine("PASS  Native APFS checkpoint 5 remounted, three files independently read without overlay");
    }
}

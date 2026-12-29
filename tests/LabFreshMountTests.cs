using Apfs.Reader.Images;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabFreshMountTests(string root)
    {
        var id=Guid.NewGuid();
        var scratch=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch")));
        string folder=Path.Combine(scratch.FullName,"fresh-apfs-"+id.ToString("N"));
        Require(!scratch.Attributes.HasFlag(FileAttributes.ReparsePoint) && !Directory.Exists(folder),"new test folder");
        Directory.CreateDirectory(folder);
        Console.WriteLine("FRESH  "+Path.GetFileName(folder));
        var run=new FreshDriveRun(folder,id);
        var seed=run.Seed();
        var first=run.Edit(seed,"first");
        run.ReadOnly(first);
        var second=run.Edit(first,"second");
        run.ReadOnly(second);
        foreach(var receipt in new[]{seed,first,second})run.Unchanged(receipt);
        Console.WriteLine("PASS  Two Windows edits, two independent APFS remounts, all source bytes unchanged");
    }

    sealed record FreshAppFile(string OriginalPath,long Size,string SHA256);
    sealed record FreshReceipt(string Image,string SHA256,FreshAppFile[] Files);

    sealed class FreshDriveRun(string folder,Guid id)
    {
        const string Pin="identity.txt",Sub="资料 · 保存",Doc="日记 📝.txt",Data="随机访问.bin",Zip="归档.zip";
        readonly string home="DriveTest-"+id.ToString("D");
        readonly byte[] token=Encoding.ASCII.GetBytes($"APFSReader fresh workspace\nDriveTest-{id:D}\n");
        string Local(string name)=>Path.Combine(folder,name);
        static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        FreshAppFile Marker=>new("/"+Pin,token.Length,Hash(token));
        static char Letter()=>"TUVWXYZ".First(DriveLetters.Free);
        static void Released(char letter)=>Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),10000),"drive released");

        public void Unchanged(FreshReceipt image)
        {
            using var f=new FileStream(Local(image.Image),FileMode.Open,FileAccess.Read,FileShare.Read);
            Require(Convert.ToHexString(SHA256.HashData(f))==image.SHA256,"unchanged "+image.Image);
        }

        // Verify the materialized image in a new session with no workspace.
        // Match an independent list, including the exact original APFS paths.
        string Open(Session s,FreshReceipt receipt)
        {
            var view=s.Inspect(s.Layout.Single());
            var c=s.Read(view.Selection.Volumes.Single());
            Require(view.Container.Latest.Xid==1 && c.Volume.Xid==1 && !c.Historical && !c.Partial &&
                s.CheckSpace() is {Complete:true,Consistent:true,CountMismatches:0,BlockedStreams:0} &&
                c.Allocations is {Complete:true,Conflicts:0,Unchecked:0},"fresh checkpoint and allocations");
            string identity=s.WorkspaceIdentity();
            Require(s.ImageCheck!.StoredSha256.Equals(receipt.SHA256,StringComparison.OrdinalIgnoreCase),
                "exact file before mount");
            var files=receipt.Files.ToDictionary(f=>f.OriginalPath);
            var dirs=new HashSet<string>();
            if(files.Count>1){dirs.Add("/"+home);dirs.Add("/"+home+"/"+Sub);}
            foreach(var e in c.Root.Descendants())
            {
                Require(!e.Renamed && e.Attributes.Count==0 && !e.UsesCompression,"ordinary path");
                if(e.IsFolder)Require(dirs.Remove(e.OriginalPath),"directory "+e.OriginalPath);
                else Require(files.Remove(e.OriginalPath,out var f) && e.Readable && e.VisibleNames==1 &&
                    e.Length==f.Size && c.ComputeHash(e).Equals(f.SHA256,StringComparison.OrdinalIgnoreCase),
                    "native file "+e.OriginalPath);
            }
            Require(dirs.Count==0 && files.Count==0 && Contents(c,Pin).SequenceEqual(token),"exact tree and run pin");
            return identity;
        }

        FreshReceipt Save(string name,FreshImage image,FreshAppFile[] expected)
        {
            string file=name+".apfs";
            string digest=Materialize(image,Local(file));
            if(name!="seed")image.VerifyWorkspace();
            var receipt=new FreshReceipt(file,digest,expected);
            using(var session=Session.Image(Local(file)))Open(session,receipt);
            using(var output=new FileStream(Local(file+".json"),FileMode.CreateNew,FileAccess.Write,FileShare.None))
                JsonSerializer.Serialize(output,receipt);
            Console.WriteLine(file+"  "+digest);
            return receipt;
        }

        public FreshReceipt Seed()
        {
            int Fill(ulong key,long offset,Span<byte> destination)
            {
                Require(key==16,"controlled seed payload");
                token.AsSpan(checked((int)offset),destination.Length).CopyTo(destination);
                return destination.Length;
            }
            using var image=new FreshImage(4,Guid.NewGuid(),Guid.NewGuid(),"Windows 交换卷",FreshTime,
                [NewItem(16,2,Pin,token.Length)],Fill);
            return Save("seed",image,[Marker]);
        }

        FreshAppFile[] Client(string phase,char letter,uint serial)
        {
            var info=new ProcessStartInfo("python.exe")
            {
                CreateNoWindow=true,UseShellExecute=false,WorkingDirectory=folder,
                RedirectStandardOutput=true,RedirectStandardError=true,
                StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8,
                ArgumentList={"-I","-B","-X","utf8",Path.GetFullPath(Path.Combine("tools","check-workspace-client.py")),
                    phase,letter.ToString(),serial.ToString(CultureInfo.InvariantCulture),id.ToString("D"),"--fresh-volume"}
            };
            using var process=Process.Start(info)!;
            var output=process.StandardOutput.ReadToEndAsync();
            var error=process.StandardError.ReadToEndAsync();
            if(!process.WaitForExit(60000))throw new IOException("Fresh volume client timed out: "+phase);
            string body=output.GetAwaiter().GetResult(),problem=error.GetAwaiter().GetResult();
            void Record(string suffix,string text)
            {
                using var log=new FileStream(Local(phase+suffix),FileMode.CreateNew,FileAccess.Write,FileShare.None);
                log.Write(Encoding.UTF8.GetBytes(text));
            }
            Record(".json",body);
            Record(".stderr",problem);
            if(process.ExitCode!=0)throw new IOException(phase+": "+problem);
            using var json=JsonDocument.Parse(body);
            var row=json.RootElement;
            Require(row.GetProperty("phase").GetString()==phase && row.GetProperty("directory").GetString()==home &&
                row.GetProperty("folder").GetString()==Sub,"client phase and owned directory");
            var files=row.GetProperty("files");
            Require(files.EnumerateObject().Count()==3,"application file count");
            var expected=new List<FreshAppFile>{Marker};
            foreach(var name in new[]{Doc,Data,Zip})
            {
                var item=files.GetProperty(name);
                long size=item.GetProperty("length").GetInt64();
                string digest=item.GetProperty("sha256").GetString()!;
                Require(size is >0 and <65536 && digest.Length==64 && digest.All(char.IsAsciiHexDigit),"file receipt");
                expected.Add(new("/"+home+"/"+Sub+"/"+name,size,digest.ToUpperInvariant()));
            }
            return expected.ToArray();
        }

        public FreshReceipt Edit(FreshReceipt source,string name)
        {
            using var s=Session.Image(Local(source.Image));
            string identity=Open(s,source);
            string work=Local(name+".apfswork");
            char letter=Letter();
            long generation;
            FreshAppFile[] files;
            // Keep the original exclusive handle through export. VerifyCommitted
            // re-reads it, then Export checks the live tree against the replay.
            using var guard=WorkspaceFileGuard.Open(work,true);
            using var log=new WorkspaceLog(guard.Stream,identity,true);
            var tree=new WorkspaceTree(s.Catalog!,log,guard.AvailableBytes);
            Require(tree.Generation==0 && log.RecoveredTailBytes==0,"new controlled workspace");
            try
            {
                using var drive=WorkspaceMount.Start(tree,letter);
                drive.Check();
                files=Client(name=="first"?"write":"revise",letter,drive.Serial);
                drive.Check();
                Require(SpinWait.SpinUntil(drive.TryDrain,10000),"writer and cached handles drained");
                generation=tree.Generation;
                Require(generation>0 && drive.Counters is {Errors:0,Reads:>0,Writes:>0,BytesWritten:>0},
                    "application used mounted files");
                Console.WriteLine($"LOCAL  {name} generation {generation}, written {drive.Counters.BytesWritten}");
            }
            finally{Released(letter);}
            Require(generation==tree.Generation && !tree.Failed,"stable drained generation");
            log.VerifyCommitted();
            if(name=="second")
                Require(files[1].Size>source.Files[1].Size && files[1].SHA256!=source.Files[1].SHA256 &&
                    files.Skip(2).SequenceEqual(source.Files.Skip(2)),"only document changed");
            Unchanged(source);
            Require(s.WorkspaceIdentity()==identity,"bound source after unmount");
            using var output=FreshWorkspace.Export(s,tree);
            var result=Save(name,output,files);
            Require(tree.Generation==generation && !tree.Failed,"read-only export");
            Unchanged(source);
            return result;
        }

        public void ReadOnly(FreshReceipt image)
        {
            using var session=Session.Image(Local(image.Image));
            Open(session,image);
            char letter=Letter();
            try
            {
                using var drive=session.Attach(letter);
                drive.Check();
                var files=Client(image.Image=="first.apfs"?"readonly-first":"readonly-second",letter,drive.Current.Serial);
                drive.Check();
                Require(files.SequenceEqual(image.Files) && drive.Counters is {Errors:0,Writes:0,Reads:>=4} &&
                    SpinWait.SpinUntil(drive.Counters.TryDrain,10000),"all four native files through the read-only drive");
            }
            finally{Released(letter);}
            Unchanged(image);
        }
    }
}

using Apfs.Core;
using Apfs.Export;
using Apfs.Mount;
using Microsoft.Win32.SafeHandles;
using System.Security.Cryptography;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExternalForkDeliveryTests(string root,bool mount)
    {
        string artifacts=Path.GetFullPath("artifacts"),project=Path.GetDirectoryName(artifacts)!;
        Require(root=="artifacts" && !artifacts.StartsWith(@"\\",StringComparison.Ordinal) &&
            typeof(Suite).Assembly.Location.StartsWith(project+'\\',StringComparison.OrdinalIgnoreCase) &&
            new DriveInfo(Path.GetPathRoot(artifacts)!) is {DriveType:DriveType.Fixed,DriveFormat:"NTFS"},
            "external fork delivery requires the local project workspace");
        var pins=new Stack<SafeFileHandle>();
        void Pin(string path)=>pins.Push(WindowsInput.Open(path,true,exact:true)!);
        try
        {
            var ancestors=new Stack<string>();
            for(string? path=artifacts;path!=null;path=Path.GetDirectoryName(path))ancestors.Push(path);
            foreach(var path in ancestors)Pin(path);
            Require(File.Exists(Path.Combine(project,"ApfsReader.slnx")),"run from the APFS Reader project root");
            Pin(Path.Combine(artifacts,"sample"));
            using var demo=WindowsInput.Open(Path.Combine(artifacts,"sample","DemoReader.apfs"),false,exact:true)!;
            Require(WindowsInput.Stamp(demo,false).Length==4*MiB,"bounded pinned demo");
            var (image,plain)=ExternalReadImage(root);
            byte[] original=SHA256.HashData(image);
            using var source=new BufferSource(image);
            var container=new Container(source);
            var view=container.OpenBest();
            var tree=view.Read(view.Volumes.Single());
            var file=tree.Find("sample")!;
            Require(!tree.NeedsAttention && file is {Readable:true,UsesCompression:true,Resource:null,ObjectId:47} &&
                file.Length==plain.Length && file.Attributes is [{Name:ForkFixture.Note,Readable:true,Length:4}],
                "only the independent note survives as an attribute");
            var plan=new CopyPlan(tree,[file],includeAttributes:true);
            Require(plan is {Files:1,Unavailable:0,ResourceForks:0,OptionalAttributes:1,ExtraCount:1} &&
                plan.Bytes==plain.Length+4 && source.DataReads==0,"one plaintext and one independent attribute");

            string target=Path.Combine(artifacts,"external-fork-"+Guid.NewGuid().ToString("N"));
            Require(CreateOutcomeDirectory(target,0),"exclusive external fork test directory");
            Pin(target);
            Require(!Directory.EnumerateFileSystemEntries(target).Any(),"fresh delivery directory");
            Console.WriteLine("External fork delivery evidence retained in "+target);
            var saved=DirectoryIndex.Save(tree,container.Uuid,null,null,null,target,null,default);
            var index=DirectoryIndex.Open(saved.Path,saved.Sha256);
            var row=index.Find(file.Path);
            Require(index.Pinned && index.Totals is {Entries:1,Files:1,WithLayout:1,Issues:0} &&
                row is {Compressed:true,Resource:false,WithLayout:true,Attributes:1,UnavailableAttributes:0} &&
                row.ObjectId==file.ObjectId && row.Length==plain.Length && row.Allocation==file.Allocation &&
                source.DataReads==0,"pinned offline listing preserves one compressed file without reading payloads");

            int headers=0,forks=0;
            source.ReadTrace=(at,_)=>
            {
                if(at==ForkFixture.HeaderBlock*Bs)Interlocked.Increment(ref headers);
                if(at==ForkFixture.ForkBlock*Bs)Interlocked.Increment(ref forks);
            };
            var batch=VerifiedCopy.Run(plan,target);
            source.ReadTrace=null;
            Require(batch is {Complete:true,VerifiedFiles:1,VerifiedAttributes:1,Planned:2} &&
                batch.VerifiedBytes==plan.Bytes && headers>=2 && forks>=2,
                "two independent source passes through external header and fork "+batch.Error);
            long reads=source.Reads;
            var audit=ArchiveAudit.Run(batch.Folder,batch.ManifestSha256);
            Require(audit is {Complete:true,Pinned:true,Planned:2,Recorded:2,VerifiedFiles:1,VerifiedAttributes:1} &&
                audit.VerifiedBytes==plan.Bytes && source.Reads==reads,"pinned audit uses only the local batch");
            var rows=File.ReadLines(batch.Manifest).Select(line=>JsonSerializer.Deserialize<JsonElement>(line))
                .Where(r=>r.GetProperty("type").GetString()=="verified").ToArray();
            Require(rows.Length==2,"receipt must not contain a third payload");
            void CheckPart(string? attribute,string relative,byte[] expected)
            {
                var record=rows.Single(r=>r.GetProperty("attribute").GetString()==attribute);
                string hash=Convert.ToHexStringLower(SHA256.HashData(expected));
                Require(record.GetProperty("id").GetUInt64()==file.ObjectId &&
                    record.GetProperty("source").GetString()==file.OriginalPath &&
                    record.GetProperty("relative").GetString()==relative &&
                    record.GetProperty("size").GetInt64()==expected.Length &&
                    record.GetProperty("first").GetString()==hash && record.GetProperty("second").GetString()==hash &&
                    record.GetProperty("readback").GetString()==hash,"receipt bytes for "+relative);
                string path=Path.Combine(batch.Folder,attribute==null?"文件":"附加数据",relative);
                Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(expected),"published bytes for "+relative);
            }
            CheckPart(null,"sample",plain);
            CheckPart(ForkFixture.Note,@"000000000000002F\0001.bin","note"u8.ToArray());
            Require(Directory.EnumerateFileSystemEntries(Path.Combine(batch.Folder,"附加数据","000000000000002F"))
                .Select(Path.GetFileName).Single()=="0001.bin","no separate packed resource file");
            if(mount)ExternalForkDrive(tree,file,plain);
            Require(!tree.Faulted && SHA256.HashData(image).AsSpan().SequenceEqual(original),"unchanged synthetic source");
            Console.WriteLine("PASS  external fork delivery, pinned copy audit and offline index");
        }
        finally{while(pins.TryPop(out var pin))pin.Dispose();}
    }

    static void ExternalForkDrive(Catalog tree,Entry file,byte[] plain)
    {
        char letter=TemporaryLetter();
        using(var drive=DriveMount.Start(tree,letter,resourceStreams:true))
        {
            drive.Check();
            string path=drive.Root+file.Name;
            Require(drive.ResourceStreams && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly),
                "read-only mount with resource streams enabled");
            StreamList(path,("::$DATA",plain.Length));
            foreach(string suffix in new[]{":AFP_Resource",":afp_resource:$DATA",":com.apple.ResourceFork",
                ":com.apple.decmpfs",":"+ForkFixture.Note})MissingStream(path+suffix);
            Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(plain) &&
                File.ReadAllBytes(path+"::$DATA").AsSpan().SequenceEqual(plain),"mounted decoded body and default stream");
            using var handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.Read,FileOptions.RandomAccess);
            Require(RandomAccess.GetLength(handle)==plain.Length,"logical mounted length");
            var rng=new Random(12839);
            byte[] bytes=new byte[631];
            foreach(int start in new[]{plain.Length,plain.Length-1,0,4091}.Concat(
                Enumerable.Range(0,32).Select(_=>rng.Next(plain.Length))))
            {
                int n=RandomAccess.Read(handle,bytes,start);
                Require(n==Math.Min(bytes.Length,plain.Length-start) &&
                    bytes.AsSpan(0,n).SequenceEqual(plain.AsSpan(start,n)),"mounted random plaintext at "+start);
            }
            drive.Check();
            Require(drive.Counters.Errors==0,"no provider error during external fork reads");
        }
        Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"external fork test drive released");
        Console.WriteLine("PASS  mounted external fork plaintext, seeks and no named payload stream");
    }
}

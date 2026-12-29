using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void Denied(Action action,string op)
    {
        try{action();}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException)
        {
            int err=e.HResult&0xffff;
            Require(err is 5 or 19 or 32 or 50 or 1 or 87 or 1314 || op=="alternate stream" && err==123,
                "unexpected failure "+op+" / "+e);
            Console.WriteLine($"  {op} refused (error {err})");
            return;
        }
        throw new Exception("A mutation unexpectedly succeeded: "+op);
    }
    static string Digest(string filename)
    {
        using var f=File.OpenRead(filename);
        return Convert.ToHexString(SHA256.HashData(f));
    }
    static char TemporaryLetter()=>"TSRUVWXYZ".First(DriveLetters.Free);
    public static void MountCheck(string root)
    {
        MountIndexGuards(root);
        var fixture=Path.Combine(root,"sample","Demo.apfs");
        const string expected="38CC626F9BA930C3F5609B228AE6DCCD7EDBF317608B65C00AA0D863CE8AA679";
        Require(Digest(fixture)==expected,"only generated fixture may receive mutation probes");
        var sourceBytes=File.ReadAllBytes(fixture);
        Require(Convert.ToHexString(SHA256.HashData(sourceBytes))==expected,"exact bytes in RAM");
        using var image=new BufferSource(sourceBytes);
        var catalog=Open(image);
        char ch=TemporaryLetter();
        Console.WriteLine($"Testing {ch}: with an in-memory copy. WinFsp {MountRuntime.Version}.");
        using(var mount=DriveMount.Start(catalog,ch))
        {
            mount.Check();
            Console.WriteLine("  confirmed Windows FILE_READ_ONLY_VOLUME");
            string file=Path.Combine(mount.Root,"欢迎使用.txt");
            Require(File.Exists(file),"mounted file exists");
            var list=Directory.GetFileSystemEntries(mount.Root,"*",SearchOption.AllDirectories);
            Require(list.Length==15,$"Explorer enumeration {list.Length}");
            foreach(var e in catalog.Root.Descendants().Where(e=>e.Readable))
            {
                string name=Path.Combine(mount.Root,e.Path.TrimStart('\\'));
                Require(File.ReadAllBytes(name).SequenceEqual(Contents(catalog,e.Path)),"mounted "+e.Path);
                Require(File.GetAttributes(name).HasFlag(FileAttributes.ReadOnly),"read-only file");
            }
            Reject<IOException>(()=>DriveMount.Start(catalog,ch),"letter already owned");
            string dst=Path.Combine(Path.GetFullPath(root),"mount-check",Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dst);
            string copy=Path.Combine(dst,"欢迎使用.txt");
            File.Copy(file,copy,false);
            Require(Digest(copy).Equals(catalog.ComputeHash(catalog.Find("欢迎使用.txt")!),StringComparison.OrdinalIgnoreCase),"Explorer copy");
            Console.WriteLine("  enumeration, reads, occupied letter and verified copy OK");
            using var stream=File.OpenRead(Path.Combine(mount.Root,@"读取测试\分段数据.bin"));
            var expectedData=Contents(catalog,@"读取测试\分段数据.bin");
            Parallel.For(0,256,new ParallelOptions{MaxDegreeOfParallelism=6},i=>
            {
                int p=i*37;
                var bytes=new byte[1025];
                int n=RandomAccess.Read(stream.SafeFileHandle,bytes,p);
                Require(n==bytes.Length && bytes.AsSpan().SequenceEqual(expectedData.AsSpan(p,n)),"parallel WinFsp read");
            });
            Require(mount.Counters.Errors==0,"reader errors: "+mount.Counters.LastError);
            mount.Check();
            Denied(()=>File.WriteAllText(Path.Combine(mount.Root,"新增.txt"),"denied"),"create");
            Denied(()=>File.WriteAllText(file,"blocked"),"overwrite");
            Denied(()=>File.AppendAllText(file,"blocked"),"append");
            Denied(()=>File.WriteAllText(file+":unused","denied"),"alternate stream");
            Denied(()=>Directory.CreateDirectory(Path.Combine(mount.Root,"新建目录")),"mkdir");
            Denied(()=>File.Move(file,file+".tmp"),"rename");
            Denied(()=>File.SetAttributes(file,FileAttributes.Normal),"attributes");
            Denied(()=>File.SetLastWriteTimeUtc(file,DateTime.UtcNow),"timestamps");
            Denied(()=>File.Delete(file),"delete");
            Require(Digest(copy)==Digest(file) && mount.Counters.Errors==0,"probes left source unchanged");
            Console.WriteLine($"  WinFsp {mount.Counters.Reads} reads, {mount.Counters.BytesRead} bytes. No callback errors.");
        }
        Require(SpinWait.SpinUntil(()=>DriveLetters.Free(ch),3000),"clean unmount");
        Require(Convert.ToHexString(SHA256.HashData(sourceBytes))==expected && Digest(fixture)==expected,"entire image unchanged");
        using(var again=DriveMount.Start(catalog,ch))
        {
            sourceBytes[40]^=2;
            Reject<InvalidDataException>(()=>catalog.Verify(),"volume changed");
            Require(SpinWait.SpinUntil(()=>!again.IsMounted && DriveLetters.Free(ch),6000),"automatic disconnect");
            sourceBytes[40]^=2;
        }
        Console.WriteLine("PASS  synthetic WinFsp drive, denied writes, unmount and change detection");
        ImageIdentity(root,fixture,expected,ch);
        SyntheticUnstable(root,fixture,ch);
        FixtureMounts(root,ch);
    }
    static void ImageIdentity(string root,string fixture,string expected,char ch)
    {
        var tmp=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"input-tests",Guid.NewGuid().ToString("N"))));
        string folder=Directory.CreateDirectory(Path.Combine(tmp.FullName,"pinned")).FullName;
        string renamed=Path.GetFullPath(Path.Combine(tmp.FullName,"moved"));
        string file=Path.Combine(folder,"change.apfs");
        File.Copy(fixture,file,false);
        Require(Path.GetDirectoryName(folder)==tmp.FullName && Path.GetDirectoryName(renamed)==tmp.FullName &&
            !Directory.Exists(renamed) && !File.Exists(renamed) && Digest(file)==expected &&
            !File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint),"owned generated image for sharing probes");
        using(var held=new FileStream(file,FileMode.Open,FileAccess.Write,FileShare.ReadWrite))
            Reject<IOException>(()=>new ImageSource(file).Dispose(),"reject open for write already held");
        using(var cancelled=new CancellationTokenSource())
        {
            cancelled.Cancel();
            Reject<OperationCanceledException>(()=>new ImageSource(file,cancelled.Token).Dispose(),"cancel before path walk");
        }
        using(var session=Apfs.Reader.Session.Image(file))
        {
            var view=session.Inspect(session.Layout.Single());
            var cat=session.Read(view.Selection.Volumes.Single());
            using var drive=session.Attach(ch);
            Require(DriveLetters.Free(ch)==false && File.Exists(Path.Combine(ch+@":\","欢迎使用.txt")),"pinned ordinary image mounted");
            Denied(()=>Directory.Move(folder,renamed),"rename pinned parent");
            Denied(()=>File.Open(file,FileMode.Open,FileAccess.Write,FileShare.ReadWrite).Dispose(),"concurrent image writer");
            cat.Verify();
            DateTime when=File.GetLastWriteTimeUtc(file);
            File.SetLastWriteTimeUtc(file,when.AddHours(-1));
            Require(File.GetLastWriteTimeUtc(file)!=when && Digest(file)==expected,"metadata change without altered bytes");
            Reject<IOException>(()=>cat.Verify(),"image identity check");
            Require(cat.Faulted && session.Failed && SpinWait.SpinUntil(()=>!drive.IsMounted && DriveLetters.Free(ch),8000),
                "timestamp change invalidates image session and removes drive");
        }
        Directory.Move(folder,renamed);
        Require(Digest(Path.Combine(renamed,Path.GetFileName(file)))==expected,"parent released at close");
        Console.WriteLine("PASS  ordinary image pins parents, blocks writers, withdraws drive on external metadata change and releases handles");
    }
    static void SyntheticUnstable(string root,string fixture,char ch)
    {
        var changing=File.ReadAllBytes(fixture);
        using var source=new TappingSource(changing);
        var c=Open(source);
        using var drive=DriveMount.Start(c,ch);
        string output=Path.GetFullPath(Path.Combine(root,"mount-check"));
        source.Callback=n=>{if(n>=2)changing[130*4096]^=0x20;};
        var mismatch=Apfs.Export.VerifiedCopy.Run(new(c,[c.Find("欢迎使用.txt")!]),output);
        Require(mismatch.Failed==1 && c.Faulted,"duplicate read mismatch");
        Require(SpinWait.SpinUntil(()=>!drive.IsMounted && DriveLetters.Free(ch),6000),"unmount on data change");
        Console.WriteLine("PASS  byte divergence without changing container header disconnects the mount");
    }
    static void FixtureMounts(string root,char ch)
    {
        static void Refused(string path)
        {
            try{using var stream=File.OpenRead(path);stream.ReadByte();}
            catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){return;}
            throw new Exception("Unreadable content opened "+path);
        }
        void CheckFree()=>Require(SpinWait.SpinUntil(()=>DriveLetters.Free(ch),4000),"reusable mount point");
        string fixtures=Path.Combine(root,"fixtures");
        using(var session=Apfs.Reader.Session.Image(Path.Combine(root,"sample","AllocationConflicts.apfs")))
        {
            var version=session.Inspect(session.Layout.Single());
            var checkedCat=session.Read(version,version.Selection.Volumes.Single());
            var review=session.CheckSpace();
            Require(review is {Complete:true,BlockedFiles:4,BlockedStreams:4} && checkedCat.Stats.ReadableFiles==7,
                "detect ordinary, sparse, multi-extent and externally compressed bitmap conflicts");
            Reject<InvalidOperationException>(()=>session.Attach(ch),"require explicit acceptance of allocation warning");
            var drive=session.Attach(ch,true);
            drive.Check();
            Reject<InvalidOperationException>(()=>session.CheckSpace(),"no policy update during active mount");
            Require(new DriveInfo(drive.Root).TotalFreeSpace==0,"suppress disputed free space");
            foreach(var e in checkedCat.Root.Descendants().Where(e=>e.Kind==EntryKind.File))
            {
                string path=Path.Combine(drive.Root,e.Path.TrimStart('\\'));
                if(!e.Readable)
                {
                    Require(File.GetAttributes(path).HasFlag(FileAttributes.Offline),"Windows marks blocked stream offline");
                    Refused(path);
                }
                else Require(Digest(path).Equals(checkedCat.ComputeHash(e),StringComparison.OrdinalIgnoreCase),"unaffected mounted digest");
            }
            Require(!checkedCat.Faulted,"allocation handling does not invalidate unrelated data");
            Console.WriteLine("PASS  WinFsp denies all four conflicted files and reads the remaining seven correctly");
        }
        CheckFree();
        using(var image=new ImageSource(Path.Combine(fixtures,"case_sensitive.img")))
        {
            var c=Open(image);
            using var drive=DriveMount.Start(c,ch);
            var info=new DriveInfo(drive.Root);
            Require(info.TotalSize==4194304 && info.TotalFreeSpace==3354624 && info.AvailableFreeSpace==3354624,
                $"Windows shared space {info.TotalSize}/{info.TotalFreeSpace}/{info.AvailableFreeSpace}");
            drive.Check();
            Console.WriteLine("PASS  Windows reports shared free space while FILE_READ_ONLY_VOLUME remains set");
            var link1=CheckMountedInfo(drive,c.Find("dir/file")!);
            var link2=CheckMountedInfo(drive,c.Find("hardlink")!);
            Require(link1.Identity==link2.Identity && link1.Volume==link2.Volume,"public hardlink pair has one Win32 identity");
            Console.WriteLine("PASS  four times and shared Win32 file identity on two names in case-sensitive APFS");
            foreach(var e in c.Root.Descendants().Where(e=>e.Readable))
            {
                string path=Path.Combine(drive.Root,e.Path.TrimStart('\\'));
                Require(Digest(path).Equals(c.ComputeHash(e),StringComparison.OrdinalIgnoreCase),"mounted digest "+e.Name);
            }
            Refused(drive.Root+@"symlink-dir\file");
            Refused(drive.Root+@"dir\file:alternate");
            Require(drive.Counters.Errors==0,"no unexpected errors");
            Console.WriteLine("PASS  real image mounted, all ordinary files incl. compressed data, hard links and blocked symlinks");
        }
        CheckFree();
        using(var image=new ImageSource(Path.Combine(fixtures,"snapshot.img")))
        {
            var selection=new Container(image).OpenBest();
            var v=selection.Volumes.Single();
            var c=selection.Read(v);
            using(var drive=DriveMount.Start(c,ch))
            {
                var map=c.Root.Descendants().Select(e=>e.Path.TrimStart('\\')).ToHashSet(StringComparer.Ordinal);
                int count=0;
                foreach(var path in Directory.EnumerateFileSystemEntries(drive.Root,"*",new EnumerationOptions
                    {AttributesToSkip=0,RecurseSubdirectories=true,IgnoreInaccessible=false,BufferSize=4096}))
                {
                    Require(map.Remove(path[3..]),"duplicate or unknown result");
                    count++;
                }
                Require(map.Count==0 && count>1024,"paged listing completeness "+map.Count);
                Require(!File.Exists(drive.Root+"file"),"live does not include versioned file");
                Console.WriteLine($"PASS  {count} items via multi-buffer directory enumeration");
            }
            CheckFree();
            var snap=selection.GetSnapshots(v).Single(s=>s.Name=="Snapshot 317");
            using var older=DriveMount.Start(selection.Read(snap),ch,true);
            Require(File.ReadAllText(older.Root+"file")=="Snapshot 317\n","real snapshot contents");
            Console.WriteLine("PASS  specific saved snapshot via WinFsp");
        }
        CheckFree();
        using(var image=new ImageSource(Path.Combine(fixtures,"large.img")))
        {
            var c=Open(image);
            using var drive=DriveMount.Start(c,ch);
            Require(Digest(drive.Root+"yomomma.bin").ToLowerInvariant()=="80b5d502bd85aec3ca3f70fb29f81cb5682784a7f6ae46ddf6ea8bec407ccfc0",
                "mounted 512MiB digest");
            Console.WriteLine($"PASS  512 MiB fragmented file through Windows file APIs, {drive.Counters.Reads} requests");
        }
        CheckFree();
        using(var image=new ImageSource(Path.Combine(root,"sample","Adversarial.apfs")))
        {
            var c=Open(image);
            Reject<InvalidOperationException>(()=>DriveMount.Start(c,ch),"partial volume explicitly acknowledged");
            using var drive=DriveMount.Start(c,ch,true);
            using var stream=File.OpenRead(drive.Root+@"边界\空白大文件.bin");
            Require(stream.Length==5L<<30,"mounted file 64 bit size");
            foreach(var offset in new[]{(1L<<32)-350,(1L<<32)+17,stream.Length-71,stream.Length})
            {
                byte[] buffer=Enumerable.Repeat((byte)77,4096).ToArray();
                int n=RandomAccess.Read(stream.SafeFileHandle,buffer,offset);
                Require(n==Math.Min(buffer.Length,stream.Length-offset) && buffer.Take(n).All(b=>b==0)
                    && buffer.Skip(n).All(b=>b==77),"5 GiB sparse read or EOF");
            }
            Refused(drive.Root+@"边界\缺失记录");
            Refused(drive.Root+@"边界\云端占位");
            Console.WriteLine("PASS  5 GiB sparse ranges including 4 GiB boundary and EOF, placeholders denied");
        }
        CheckFree();
    }
}

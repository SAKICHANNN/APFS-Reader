using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void FreshImageFileTests(string root)
    {
        string dir=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch",
            "fresh-"+Guid.NewGuid().ToString("N")))).FullName;
        var nested=Directory.CreateDirectory(Path.Combine(dir,"镜像目录")).FullName;
        string At(string name)=>Path.Combine(nested,name+".apfs");
        static void Occupy(string path)
        {
            using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write("already present"u8);
        }
        static void AssertPinned(string folder)
        {
            using var probe=OpenMetadata(folder,0x10000,7,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
            Require(probe.IsInvalid && Marshal.GetLastPInvokeError()==32,"directory pinned against renaming");
        }
        void Exclusive(string path)
        {
            Reject<IOException>(()=>{using var other=File.Open(path,FileMode.Open,FileAccess.Read,
                FileShare.ReadWrite|FileShare.Delete);},"image handle excludes other readers");
        }
        const long reserve=128L<<20;
        FreshImageFile.RequireRoom(reserve,0);
        FreshImageFile.RequireRoom(reserve+5,5);
        Reject<IOException>(()=>FreshImageFile.RequireRoom(reserve-1,0),"check reserve after writing");
        Reject<IOException>(()=>FreshImageFile.RequireRoom(reserve+4,5),"include prospective length");
        Reject<IOException>(()=>FreshImageFile.RequireRoom(long.MaxValue,long.MaxValue),"capacity overflow");
        Reject<IOException>(()=>FreshImageFile.RequireRoom(long.MaxValue,-1),"invalid remaining length");
        foreach(string bad in new[]{"",@"relative.apfs",@"D:relative.apfs",@"\\example\server\new.apfs",
            @"\\?\D:\new.apfs",@"\\.\PhysicalDrive0",@"D:\a:stream.apfs",@"D:\folder.\a.apfs",@"D:\a\..\b.apfs",
            @"D:\b.sparsebundle\c.apfs",@"D:\a.apfswork",@"D:\a.partial",@"D:\.apfs",@"D:\CON.apfs",
            @"D:\AUX.tmp.apfs",@"D:\a.apfs ",@"D:\a.apfs:other","D:\\\ud800.apfs","D:\\a\u202e.apfs"})
            Reject<IOException>(()=>WorkspaceFileGuard.CheckImagePath(bad),"reject image path syntax only");
        Reject<IOException>(()=>WorkspaceFileGuard.CheckPath(At("new")),"no workspace opening mode for images");
        Reject<ArgumentOutOfRangeException>(()=>FreshImageFile.Create(At("zero"),0),"zero length");
        Reject<ArgumentOutOfRangeException>(()=>FreshImageFile.Create(At("negative"),-1),"negative length");
        Reject<IOException>(()=>FreshImageFile.Create(At("over-capacity"),long.MaxValue),"preflight before creation");
        Reject<IOException>(()=>FreshImageFile.Create(At(@"missing\sub"),8),"never synthesize parent directories");
        Require(!Directory.EnumerateFileSystemEntries(nested).Any(),"invalid requests leave no files");

        var bytes=new byte[(1<<20)+17];
        new Random(572).NextBytes(bytes);
        string target=At("全新镜像"),partial;
        var image=FreshImageFile.Create(target,bytes.Length);
        try
        {
            partial=image.PartialPath;
            Require(Path.GetDirectoryName(partial)==nested && partial.EndsWith(".partial",StringComparison.Ordinal) &&
                File.Exists(partial) && !File.Exists(target),"only fresh partial in requested folder");
            AssertPinned(dir);
            AssertPinned(nested);
            Exclusive(partial);
            Reject<InvalidOperationException>(()=>_=image.Sha256,"no hash before reread");
            image.Append(bytes.AsSpan(0,1));
            image.Append(bytes.AsSpan(1,65536));
            image.Append(bytes.AsSpan(65537));
            Require(image.Written==bytes.Length && !File.Exists(target),"written data not published");
            var reports=new List<ScanProgress>();
            var view=image.Seal(progress:new OnLocalProgress(reports.Add));
            Require(image.Sha256==Convert.ToHexString(SHA256.HashData(bytes)) && view.Length==bytes.Length &&
                reports[0].Count==0 && reports[^1].Count==bytes.Length && reports[^1].Total==bytes.Length,
                "sealed image hash and progress");
            byte[] read=new byte[bytes.Length];
            view.Read(65535,read.AsSpan(65535));
            view.Read(0,read.AsSpan(0,65535));
            view.Read(bytes.Length,[]);
            Require(read.AsSpan().SequenceEqual(bytes) && !File.Exists(target),"random sealed reread before publish");
            Exclusive(partial);
            image.Commit();
            Require(File.Exists(target) && !File.Exists(partial),"relative no-replace rename in pinned directory");
            Exclusive(target);
            Reject<InvalidOperationException>(()=>image.Commit(),"publish once");
            Reject<InvalidOperationException>(()=>image.Append([7]),"no writing published image");
            Reject<InvalidOperationException>(()=>view.Read(0,read),"view invalidated after publication");
            Require(!read.AsSpan().ContainsAnyExcept((byte)0),"failed read clears buffer");
            view.Dispose();
        }
        finally{image.Dispose();image.Dispose();}
        Require(File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes),"reopen final bytes");
        Reject<IOException>(()=>FreshImageFile.Create(target,1),"existing file");
        Reject<IOException>(()=>FreshImageFile.Create(target.ToUpperInvariant(),1),"existing alias");
        Reject<IOException>(()=>FreshImageFile.Create(Directory.CreateDirectory(At("folder")).FullName,1),
            "existing directory");
        Require(File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes) && !Directory.EnumerateFiles(nested,"*.partial").Any(),
            "existing names are refused before staging");

        // 两个同目标写入者可分别生成独立临时文件。已改名的第一个文件绝不可被第二个覆盖。
        string race=At("race");
        using(var first=FreshImageFile.Create(race,1))
        using(var other=FreshImageFile.Create(race,1))
        {
            Require(first.PartialPath!=other.PartialPath,"random partial siblings");
            first.Append([3]);
            other.Append([9]);
            using(var view=first.Seal())view.Read(0,new byte[1]);
            using(var view=other.Seal())view.Read(0,new byte[1]);
            first.Commit();
            first.Dispose();
            Reject<IOException>(()=>other.Commit(),"second publication cannot replace winner");
            Reject<InvalidOperationException>(()=>other.Commit(),"failed publish locked");
            other.Dispose();
            Require(File.ReadAllBytes(race) is [3] && File.ReadAllBytes(other.PartialPath) is [9],
                "loser retained with .partial extension");
        }

        string claimed=At("claimed");
        using(var candidate=FreshImageFile.Create(claimed,3))
        {
            candidate.Append([1,2,3]);
            using(var view=candidate.Seal())view.Read(0,new byte[1]);
            Occupy(claimed);
            Reject<IOException>(()=>candidate.Commit(),"target claimed after validation");
            Require(File.ReadAllBytes(claimed).AsSpan().SequenceEqual("already present"u8),"late collision preserved");
        }

        for(int phase=0;phase<9;phase++)
        {
            string name=At("interrupted-"+phase);
            using var failed=FreshImageFile.Create(name,3);
            failed.Append([4]);
            if(phase==0)Reject<IOException>(()=>failed.Append([5,6,7]),"no overrun");
            else if(phase==1)Reject<IOException>(()=>failed.Seal(),"no short seal");
            else if(phase==2)Reject<InvalidOperationException>(()=>failed.Commit(),"no pre-seal commit");
            else
            {
                failed.Append([5,6]);
                if(phase==3)
                {
                    using var stop=new CancellationTokenSource();
                    Reject<OperationCanceledException>(()=>failed.Seal(stop.Token,new OnLocalProgress(p=>
                        {if(p.Count==p.Total)stop.Cancel();})),"cancel at final read");
                }
                else
                {
                    using var view=failed.Seal();
                    if(phase==4)
                    {
                        view.Read(0,[]);
                        Reject<InvalidOperationException>(()=>failed.Commit(),"actual caller inspection required");
                    }
                    else
                    {
                        view.Read(0,new byte[1]);
                        if(phase==5)Reject<InvalidOperationException>(()=>failed.Append([7]),"no post-seal write");
                        if(phase==6)Reject<OperationCanceledException>(()=>failed.Commit(new(true)),"late cancel");
                        if(phase==7)
                        {
                            byte[] dest=[1,2,3];
                            Reject<InvalidDataException>(()=>view.Read(1,dest),"out of range");
                            Require(dest is [0,0,0],"no partial data after bounds failure");
                        }
                        if(phase==8)
                        {
                            view.Dispose();
                            Reject<ObjectDisposedException>(()=>view.Read(0,new byte[1]),"reader lifetime");
                        }
                    }
                }
            }
            Reject<InvalidOperationException>(()=>failed.Commit(),"terminal image failure");
            failed.Dispose();
            Require(!File.Exists(name) && File.Exists(failed.PartialPath) &&
                new FileInfo(failed.PartialPath).Length==(phase<3?1:3),"retain exact incomplete data without publishing");
        }
        string abandoned=At("abandoned");
        using(var open=FreshImageFile.Create(abandoned,3))
        {
            open.Append([7,8,9]);
            using var view=open.Seal();
            view.Read(0,new byte[3]);
        }
        Require(!File.Exists(abandoned),"dispose never publishes");

        using(var orphan=WorkspaceFileGuard.StageImage(At("orphan"),1))
        {
            orphan.Stream.Write([1]);
            Reject<InvalidOperationException>(()=>orphan.PublishStage(image,default),"no unrelated owner can publish");
            Require(!File.Exists(At("orphan")),"raw partial without verified owner never published");
        }
        string work=Path.Combine(nested,"regression.apfswork");
        using(var current=WorkspaceFileGuard.Open(work,true))
        {
            current.Stream.Write([1,2,3]);
            Reject<InvalidOperationException>(()=>current.PublishStage(image,default),"workspace handle lacks rename capability");
            Exclusive(work);
        }
        Reject<IOException>(()=>WorkspaceFileGuard.Open(work,true),"workspace create still refuses overwrite");
        using(var reopened=WorkspaceFileGuard.Open(work,false))
            Require(reopened.Stream.Length==3 && reopened.Stream.ReadByte()==1,"original workspace path reopens unchanged");
        Console.WriteLine("PASS fresh image storage: exclusive stage, sealed reads, non-replacing rename, failures");
    }
}

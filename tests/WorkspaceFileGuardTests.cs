using Apfs.Mount;
using Apfs.Reader;
using System.Runtime.InteropServices;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceFileGuardTests(string root)
    {
        // 危险名称只测试字符串检查。不打开设备、网络地址或创建链接目录。
        foreach(string bad in new[]{
            "",@"abc.apfswork",@"\abc.apfswork",@"D:abc.apfswork",@"\\host\folder\a.apfswork",
            @"\\?\D:\a.apfswork",@"\\.\PhysicalDrive0",@"D:\a.apfswork:stream",@"D:\a.apfswork::$DATA",
            @"D:\a.\b.apfswork",@"D:\a \b.apfswork",@"D:\a\\b.apfswork",@"D:\.\a.apfswork",
            @"D:\a\..\abc.apfswork",@"D:\a/abc.apfswork",@"D:\a\NUL.apfswork",@"D:\COM¹.apfswork",
            @"D:\LPT1 .apfswork",@"D:\ a.apfswork",@"D:\foo..apfswork",@"D:\.apfswork",@"D:\a.apfswork.",
            @"D:\a.apfswork ",@"D:\a.apfswork\",@"D:\a?b.apfswork",@"D:\f.sparsebundle\part.apfswork",
            @"D:\raw.apfs",@"D:\sample.img",@"D:\a.apfswork.txt","D:\\test\u202e.apfswork","D:\\a\ud800.apfswork",
            "D:\\"+new string('a',256)+".apfswork","D:\\"+string.Concat(Enumerable.Repeat("a\\",256))+"b.apfswork"})
            Reject<IOException>(()=>WorkspaceFileGuard.CheckPath(bad),"workspace path rejected");
        Require(WorkspaceFileGuard.CheckPath(@"D:\图像 1\旅行.apfswork") is ["图像 1","旅行.apfswork"],
            "ordinary path spelling retained");

        string dir=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"guard-"+Guid.NewGuid().ToString("N")))).FullName;
        string nested=Directory.CreateDirectory(Path.Combine(dir,"照片 1")).FullName;
        string At(string name)=>Path.Combine(nested,name);
        string path=At("本地 Work.apfswork"),id=new string('5',64);
        void Denied(string target,bool create)
        {
            Reject<IOException>(()=>{using var rejected=WorkspaceFileGuard.Open(target,create);},"guard denied "+Path.GetFileName(target));
        }
        static void Pin(string directory,bool held)
        {
            // 仅探测 DELETE 访问的共享冲突，不重命名、不删除，也不设置删除标记。
            using var probe=OpenMetadata(directory,0x10000,7,IntPtr.Zero,3,0x02200000,IntPtr.Zero);
            int error=Marshal.GetLastPInvokeError();
            Require(held?probe.IsInvalid && error==32:!probe.IsInvalid,"parent lock state "+held+" / "+error);
        }
        Pin(dir,false);
        Pin(nested,false);
        Denied(path,false);
        Require(!File.Exists(path),"open existing never creates");
        Denied(Path.Combine(dir,"照片 1","不存在","missing.apfswork"),true);
        Require(!Directory.Exists(At("不存在")),"parents never synthesized");

        long size;
        WorkspaceChunk block;
        var guard=WorkspaceFileGuard.Open(path,true);
        try
        {
            Pin(dir,true);
            Pin(nested,true);
            Require(guard.Stream.CanRead && guard.Stream.CanWrite && guard.Stream.Length==0 &&
                guard.AvailableBytes()>0,"fresh fixed local file with known quota");
            Denied(path,true);
            Denied(path,false);
            Reject<IOException>(()=>{using var other=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);},
                "exclusive against ordinary reader");
            using(var log=new WorkspaceLog(guard.Stream,id,true))
            {
                block=log.Append([1,2,3,4]);
                log.Commit("snapshot"u8);
                size=guard.Stream.Length;
                Require(size>0 && guard.AvailableBytes()>0,"handle capacity after commit");
            }
            Require(!guard.Stream.CanRead,"log closes file first");
            Reject<ObjectDisposedException>(()=>guard.AvailableBytes(),"capacity has no path fallback");
            Pin(dir,true);
            Pin(nested,true);
        }
        finally{guard.Dispose();guard.Dispose();}
        Pin(dir,false);
        Pin(nested,false);
        var concurrent=WorkspaceFileGuard.Open(path,false);
        Parallel.For(0,8,_=>concurrent.Dispose());
        Require(!concurrent.Stream.CanRead,"concurrent guard disposal");
        Pin(nested,false);

        var expected=File.ReadAllBytes(path);
        Denied(path,true);
        Denied(At("本地 work.apfswork"),false);
        using(var held=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
            Denied(path,false);
        using(var previous=WorkspaceFileGuard.Open(path,false))
        {
            Require(previous.Stream.Length==size,"open existing preserves size");
            using var log=new WorkspaceLog(previous.Stream,id,false);
            byte[] bytes=new byte[4];
            log.Read(block,bytes);
            Require(bytes is [1,2,3,4] && log.Metadata!.AsSpan().SequenceEqual("snapshot"u8),"reopened original content");
        }
        Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(expected),"existing bytes identical");

        string unrelated=At("同扩展名.apfswork");
        using(var file=new FileStream(unrelated,FileMode.CreateNew))file.Write("unrelated"u8);
        Denied(unrelated,true);
        using(var previous=WorkspaceFileGuard.Open(unrelated,false))
            Reject<InvalidDataException>(()=>new WorkspaceLog(previous.Stream,id,false),"unrelated file rejected by log");
        Require(File.ReadAllBytes(unrelated).AsSpan().SequenceEqual("unrelated"u8),"unrelated data unchanged");

        string duplicate=At("linked.apfswork");
        Require(LocalHardLink(duplicate,unrelated,IntPtr.Zero),"internal hard link fixture");
        Denied(duplicate,false);
        Denied(unrelated,false);
        Denied(Directory.CreateDirectory(At("folder.apfswork")).FullName,false);
        string streams=At("named.apfswork");
        using(var file=new FileStream(streams,FileMode.CreateNew))file.Write("plain"u8);
        using(var ads=new FileStream(streams+":extra",FileMode.CreateNew))ads.Write("other"u8);
        Denied(streams,false);
        Require(File.ReadAllBytes(streams).AsSpan().SequenceEqual("plain"u8),"named stream fixture preserved");
        Pin(dir,false);
        Pin(nested,false);
        Console.WriteLine("PASS workspace file guard: native creation, exclusive identity, fixed volume, pins and aliases");
    }
}

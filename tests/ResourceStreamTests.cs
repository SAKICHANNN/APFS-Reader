using Apfs.Core;
using Apfs.Mount;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
namespace Apfs.Tests;

internal static partial class Suite
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct StreamData
    {
        public long Size;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=296)]public string Name;
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern IntPtr FindFirstStreamW(string path,int level,out StreamData data,uint flags);
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    static extern bool FindNextStreamW(IntPtr handle,out StreamData data);
    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    static extern bool FindClose(IntPtr handle);

    static void StreamList(string path,params (string Name,long Size)[] expected)
    {
        var handle=FindFirstStreamW(path,0,out var data,0);
        if(handle==new IntPtr(-1))
        {
            int error=Marshal.GetLastWin32Error();
            Require(expected.Length==0 && error==38,$"无法枚举数据流 {path}，错误 {error}");
            return;
        }
        try
        {
            int i=0;
            do
            {
                Require(i<expected.Length && expected[i++]==(data.Name,data.Size),
                    $"数据流不符 {path}，实际为 {data.Name}，共 {data.Size} 字节");
            }
            while(FindNextStreamW(handle,out data));
            Require(Marshal.GetLastWin32Error()==38 && i==expected.Length,"未完整枚举数据流 "+path);
        }
        finally{FindClose(handle);}
    }

    static void MissingStream(string path)
    {
        using var handle=OpenMetadata(path,0x80000000,7,IntPtr.Zero,3,0,IntPtr.Zero);
        int err=Marshal.GetLastWin32Error();
        Require(handle.IsInvalid && err is 2 or 3 or 123,$"不应允许访问 {path}，错误 {err}");
    }

    static void CheckFork(DriveMount mount,Catalog catalog,Entry entry,byte[] expected)
    {
        string path=mount.Letter+":"+entry.Path;
        StreamList(path,("::$DATA",entry.Length),(":AFP_Resource:$DATA",expected.Length));
        var file=CheckMountedInfo(mount,entry);
        byte[] main=Contents(catalog,entry.Path);
        Require(File.ReadAllBytes(path).SequenceEqual(main) && File.ReadAllBytes(path+"::$DATA").SequenceEqual(main),
            "正文与未命名流一致");
        foreach(string suffix in new[]{":AFP_Resource",":afp_resource",":AFP_Resource:$DATA"})
        {
            using var stream=File.OpenRead(path+suffix);
            Require(stream.Length==expected.Length && WinIdentity(stream.SafeFileHandle,out var id) &&
                id.Identity==file.Identity && id.Volume==file.Volume && (id.Flags&1)!=0,"资源分支长度、标识和只读属性");
            foreach(int at in new[]{0,expected.Length-2,expected.Length,1})
            {
                byte[] buffer=new byte[expected.Length+11];
                int n=RandomAccess.Read(stream.SafeFileHandle,buffer,at);
                Require(buffer.AsSpan(0,n).SequenceEqual(expected.AsSpan(at)),"资源分支读取范围 "+at);
            }
        }
        foreach(string other in new[]{":com.apple.ResourceFork",":AFP_AfpInfo",":Zone.Identifier",":AFP_Resource2",
            ":AFP_Resource:other",":$DATA",@":AFP_Resource\child"})
            MissingStream(path+other);
    }

    public static void StreamMountCheck(string root)
    {
        char letter=TemporaryLetter();
        Console.WriteLine($"WinFsp {MountRuntime.Version}，测试盘符 {letter}");
        void Released()=>Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"卸载测试盘符");
        string file=Path.Combine(root,"sample","References.apfs");
        const string pin="57486668F7636A34E354EE017DBC131FA48413EC206B3A6D0B937C1B5E05BCB4";
        byte[] bytes=File.ReadAllBytes(file);
        Require(Convert.ToHexString(SHA256.HashData(bytes))==pin,"只对已知内存样本检查写入权限");
        using var source=new BufferSource(bytes);
        var volumes=new Container(source).OpenBest();
        var catalog=volumes.Read(volumes.Volumes.Last());
        var e=catalog.Find("打开我.txt")!;
        using(var drive=DriveMount.Start(catalog,letter))
        {
            drive.Check();
            Require(!drive.ResourceStreams && File.ReadAllBytes(drive.Root+e.Name).SequenceEqual(Contents(catalog,e.Path)),
                "默认只提供正文");
            MissingStream(drive.Root+e.Name+":AFP_Resource");
        }
        Released();
        using(var drive=DriveMount.Start(catalog,letter,resourceStreams:true))
        {
            drive.Check();
            Require(drive.ResourceStreams,"显式启用资源分支");
            CheckFork(drive,catalog,e,"Mac data"u8.ToArray());
            string fork=drive.Root+e.Name+":AFP_Resource";
            foreach(uint access in new uint[]{0x40000000,4,0x10000})
            {
                using var handle=OpenMetadata(fork,access,7,IntPtr.Zero,3,0,IntPtr.Zero);
                int err=Marshal.GetLastWin32Error();
                Require(handle.IsInvalid && err is 5 or 19,$"拒绝资源分支变更权限 {access:x}，错误 {err}");
            }
            Require(File.ReadAllBytes(fork).AsSpan().SequenceEqual("Mac data"u8) && drive.Counters.Errors==0,
                "权限检查后资源分支保持原样");
        }
        Released();
        Require(Convert.ToHexString(SHA256.HashData(bytes))==pin && Digest(file)==pin,"源镜像和内存样本保持原样");
        Console.WriteLine("通过  默认关闭、中文名称、资源分支读取和拒写");

        // 只在内存样本上造成资源分支归属冲突，正文不受影响。
        var page=bytes.AsSpan(73*4096,4096);
        BinaryPrimitives.WriteUInt64LittleEndian(page[(4096-60+8)..],9000);
        FixtureChecksum(page);
        var changed=new Container(source).OpenBest();
        var blocked=changed.Read(changed.Volumes.Last());
        var entry=blocked.Find(e.Name)!;
        Require(entry is {Readable:true,Resource.Readable:false} && blocked.NeedsAttention,"隔离归属冲突");
        using(var drive=DriveMount.Start(blocked,letter,true,resourceStreams:true))
        {
            string path=drive.Root+e.Name;
            StreamList(path,("::$DATA",entry.Length));
            MissingStream(path+":AFP_Resource");
            Require(File.ReadAllBytes(path).SequenceEqual(Contents(blocked,entry.Path)),"保留可读正文");
        }
        Released();
        Console.WriteLine("通过  不可读的分支不可枚举或打开");
        foreach(string name in new[]{"case_sensitive","case_insensitive"})
        {
            using var image=new ImageSource(Path.Combine(root,"fixtures",name+".img"));
            var tree=Open(image);
            using(var drive=DriveMount.Start(tree,letter,resourceStreams:true))
            {
                drive.Check();
                var resource=tree.Find("dir/resourcefork")!;
                Require(resource.Length==0,"公开样本正文为空");
                CheckFork(drive,tree,resource,"Resource fork data\n"u8.ToArray());
                foreach(var item in tree.Root.Descendants().Where(item=>item.Readable && item!=resource))
                {
                    string path=letter+":"+item.Path;
                    StreamList(path,("::$DATA",item.Length));
                    MissingStream(path+":AFP_Resource");
                    Require(Digest(path).Equals(tree.ComputeHash(item),StringComparison.OrdinalIgnoreCase),"正文摘要 "+path);
                }
                StreamList(drive.Root+"dir");
                MissingStream(drive.Root+"dir:AFP_Resource");
                MissingStream(drive.Root+@"dir\xattr-large:xattr-large");
                MissingStream(drive.Root+@"dir\compressed-zlib-fork:com.apple.decmpfs");
                Require(drive.Counters.Errors==0,"挂载回调异常 "+drive.Counters.LastError);
                drive.Check();
            }
            Released();
            Console.WriteLine($"通过  {name} 的空正文、独立资源分支、压缩文件、普通属性和卸载检查");
        }
        StreamCopyChecks(root);
        Console.WriteLine($"通过  {count} 项命名流检查，已释放测试盘符");
    }
}

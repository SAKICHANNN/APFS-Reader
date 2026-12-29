using Apfs.Core;
using Apfs.Mount;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LinkMountChecks(string root)
    {
        const string pin="51395429E282DE3553735F0C9B3129300012A6E47080A1941D560DEFEEAEF4B8";
        string path=Path.Combine(root,"sample","IdentityWarnings.apfs");
        using var image=new ImageSource(path);
        Require(image.Length==163840,"仅使用合成的归属核对镜像");
        byte[] bytes=new byte[163840];
        image.Read(0,bytes);
        Require(Convert.ToHexString(SHA256.HashData(bytes))==pin,"已核实归属核对镜像的摘要");
        char letter=TemporaryLetter();
        Console.WriteLine($"WinFsp {MountRuntime.Version}，临时盘符 {letter}");
        foreach(bool streams in new[]{false,true})
        {
            using var source=new BufferSource(bytes);
            int forbidden=0;
            source.ReadTrace=(at,n)=>
            {
                if(at<36*4096 && at+n>34*4096)Interlocked.Increment(ref forbidden);
            };
            var tree=Open(source);
            Require(tree.Partial && tree.Log.Count("entry.identity")==2 && tree.Log.Count("link.uncertain")==2 &&
                DriveLetters.Free(letter),"核对条目和盘符状态");
            try
            {
                using var drive=DriveMount.Start(tree,letter,allowUncertain:true,resourceStreams:streams);
                drive.Check();
                Require(drive.ResourceStreams==streams,"命名流状态与本次选择一致");
                void Listed(string folder,params string[] names)
                {
                    var actual=Directory.EnumerateFileSystemEntries(Path.Combine(drive.Root,folder))
                        .Select(p=>Path.GetFileName(p)).Order(StringComparer.Ordinal);
                    Require(actual.SequenceEqual(names.Order(StringComparer.Ordinal)),"Windows 目录名与样本一致 "+folder);
                }
                Listed("","冲突甲.txt","受影响","待核对.txt","正常");
                Listed("受影响","冲突乙.txt","正常同级.txt","导入");
                Listed(@"受影响\导入","单向警告.txt");
                Listed("正常","可读.txt");
                static void NoResource(string file)
                {
                    foreach(string suffix in new[]{":AFP_Resource",":afp_resource",":AFP_Resource:$DATA",":com.apple.ResourceFork"})
                        MissingStream(file+suffix);
                }
                foreach(string name in new[]{"冲突甲.txt",@"受影响\冲突乙.txt"})
                {
                    var entry=tree.Find(name)!;
                    string file=Path.Combine(drive.Root,name);
                    Require(entry is {Kind:EntryKind.Ambiguous,Readable:false,ObjectId:0,Attributes.Count:0} &&
                        entry.OriginalName==Path.GetFileName(name) && File.GetAttributes(file).HasFlag(FileAttributes.Offline),
                        "隔离项目应保留原名并标为脱机 "+name);
                    CheckMountedInfo(drive,entry);
                    foreach(string suffix in new[]{"","::$DATA"})
                    foreach(uint access in new uint[]{1,0x80000000})
                    {
                        using var handle=OpenMetadata(file+suffix,access,7,IntPtr.Zero,3,0,IntPtr.Zero);
                        int error=Marshal.GetLastWin32Error();
                        Require(handle.IsInvalid && (error==1392 || !streams && suffix!="" && error==123),
                            $"应拒绝读取隔离项目 {name}{suffix}，资源分支 {streams}，错误 {error}");
                    }
                    if(streams)StreamList(file);
                    NoResource(file);
                }
                foreach(var (name,id,expected,warning) in new (string,ulong,string,bool)[]{
                    ("待核对.txt",63,"review-root\n",true),(@"受影响\导入\单向警告.txt",64,"review-nested\n",true),
                    (@"受影响\正常同级.txt",65,"healthy-peer\n",false),(@"正常\可读.txt",66,"healthy-folder\n",false)})
                {
                    var entry=tree.Find(name)!;
                    string file=Path.Combine(drive.Root,name);
                    Require(entry.Readable && (entry.IdentityNotice!=null)==warning && entry.ObjectId==id &&
                        CheckMountedInfo(drive,entry).Identity==id && File.ReadAllBytes(file).AsSpan().SequenceEqual(
                            System.Text.Encoding.ASCII.GetBytes(expected)),"核实文件编号与正文 "+name);
                    if(streams && id==63)CheckFork(drive,tree,entry,"review-attribute\n"u8.ToArray());
                    else
                    {
                        if(streams)StreamList(file,("::$DATA",entry.Length));
                        NoResource(file);
                    }
                }
                drive.Check();
                Require(!tree.Faulted && drive.Counters.Errors==0,"局部拒读后其他文件和只读卷仍可用");
            }
            finally
            {
                Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"临时盘符已释放");
                Console.WriteLine($"已释放测试盘符 {letter}，资源分支 {streams}");
                Require(image.SameFile && Digest(path)==pin && Convert.ToHexString(SHA256.HashData(bytes))==pin,
                    "镜像与测试缓冲区均未变化");
            }
            Require(Volatile.Read(ref forbidden)==0,"没有读取两个交叉目标的正文块");
            Console.WriteLine($"通过  归属冲突拒读、警告和正常文件可读、资源分支 {streams}，原镜像摘要不变");
        }
    }
}

using Apfs.Core;
using Apfs.Mount;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void StreamClaimMountChecks(string root)
    {
        const string body="FB0D34965F5915FE644AD9F952EE4F2E7E393B4E1C63BBC1F123B46869B347AA";
        const string other="C8B4A2788A0CA0E98EDD099CE65D97005784F71B42C204595FCD59F09F9349FD";
        var references=File.ReadAllBytes(Path.Combine(root,"sample","References.apfs"));
        var native=File.ReadAllBytes(Path.Combine(root,"fixtures","case_sensitive.img"));
        Require(Convert.ToHexString(SHA256.HashData(references))=="57486668F7636A34E354EE017DBC131FA48413EC206B3A6D0B937C1B5E05BCB4" &&
            Convert.ToHexString(SHA256.HashData(native))=="8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2",
            "仅使用已核对的合成卷与公开硬链接样本");
        char letter=TemporaryLetter();
        Console.WriteLine($"WinFsp {MountRuntime.Version}，测试盘符 {letter}");
        void Mounted(Catalog tree,bool partial,Action<DriveMount> check)
        {
            Require(tree.NeedsAttention==partial && DriveLetters.Free(letter),"目录风险状态与临时盘符");
            try
            {
                using var drive=DriveMount.Start(tree,letter,allowUncertain:partial,resourceStreams:true);
                drive.Check();
                Require(drive.ResourceStreams,"已启用资源分支");
                check(drive);
                drive.Check();
                Require(!tree.Faulted && drive.Counters.Errors==0,"局部拒读不应断开来源或产生挂载错误");
            }
            finally
            {
                Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"释放本次挂载的临时盘符");
                Console.WriteLine($"已释放测试盘符 {letter}");
            }
        }
        static string PathOn(DriveMount drive,Entry file)=>drive.Letter+":"+file.Path;
        static void Blocked(DriveMount drive,Entry file)
        {
            string path=PathOn(drive,file);
            Require(!file.Readable && File.GetAttributes(path).HasFlag(FileAttributes.Offline),
                "不可读文件仍应显示为脱机项目");
            CheckMountedInfo(drive,file);
            // 只认文件本身被判为损坏。路径消失、共享冲突、卷断开等不能算通过。
            foreach(var target in new[]{path,path+"::$DATA"})
                foreach(uint access in new uint[]{1,0x80000000})
                {
                    using var handle=OpenMetadata(target,access,7,IntPtr.Zero,3,0,IntPtr.Zero);
                    int error=Marshal.GetLastWin32Error();
                    Require(handle.IsInvalid && error==1392,$"Windows 应拒绝打开冲突正文 {target}，错误 {error}");
                }
        }
        static void NoFork(DriveMount drive,Entry file)
        {
            string path=PathOn(drive,file);
            StreamList(path,("::$DATA",file.Length));
            foreach(var suffix in new[]{":AFP_Resource",":afp_resource",":AFP_Resource:$DATA"})
                MissingStream(path+suffix);
        }

        foreach(var scenario in new[]{"正文长度冲突","正文与资源分支混用","仅正文有引用依据","相容克隆"})
        {
            var image=(byte[])references.Clone();
            var leaf=image.AsSpan(52*4096,4096);
            bool clone=scenario=="相容克隆",mixed=scenario is "正文与资源分支混用" or "仅正文有引用依据";
            bool keepBody=scenario=="仅正文有引用依据";
            if(mixed)WriteUInt64LittleEndian(leaf[(3682+4)..],3001);
            else WriteUInt64LittleEndian(leaf[(3354+8)..],3001);
            if(clone)
            {
                WriteUInt64LittleEndian(leaf[(3734+48)..],0x400);
                WriteUInt64LittleEndian(leaf[(3354+48)..],0x410);
                WriteInt64LittleEndian(leaf[(3354+100)..],32);
                WriteInt64LittleEndian(leaf[(3354+124)..],32);
                ClaimRecords(image,2,true);
            }
            if(keepBody)ClaimRecords(image,1,false);
            FixtureChecksum(leaf);
            using var source=new BufferSource(image);
            var volume=new Container(source).OpenBest();
            var tree=volume.Read(volume.Volumes.Last());
            var a=tree.Find("打开我.txt")!;
            var b=tree.Find("共享.bin")!;
            var good=tree.Find("二段.bin")!;
            int touches=0;
            source.ReadTrace=(at,n)=>{if(at<56*4096 && at+n>55*4096)Interlocked.Increment(ref touches);};
            Mounted(tree,!clone,drive=>
            {
                if(clone)
                {
                    Require(a.ObjectId!=b.ObjectId && Digest(PathOn(drive,a))==body && Digest(PathOn(drive,b))==body,
                        "相容克隆保持各自身份和正确的相同正文");
                    CheckFork(drive,tree,a,"Mac data"u8.ToArray());
                    NoFork(drive,b);
                }
                else
                {
                    if(keepBody)Require(Digest(PathOn(drive,a))==body,"已确认的正文仍可读取");
                    else Blocked(drive,a);
                    NoFork(drive,a);
                    if(mixed)Require(Digest(PathOn(drive,b))=="411062C675B8DDC340D18EDCA08E0C8C6E9D7B1784A932EEFC5A97F0EBE54767",
                        "其他共享文件不受影响");
                    else Blocked(drive,b);
                }
                Require(Digest(PathOn(drive,good))==other,"独立文件的 Windows 读回摘要保持不变");
            });
            Require((touches>0)==(clone||keepBody),"仅在正文可读时访问目标数据区段");
            Console.WriteLine("通过  "+scenario);
        }
        var page=native.AsSpan(196*4096,4096);
        Require(ReadUInt32LittleEndian(page[2338..])==1,"硬链接的初始数据流引用数");
        WriteUInt32LittleEndian(page[2338..],0);
        FixtureChecksum(page);
        using var raw=new BufferSource(native);
        var links=Open(raw);
        int blockedReads=0;
        raw.ReadTrace=(at,n)=>{if(at<96*4096 && at+n>95*4096)Interlocked.Increment(ref blockedReads);};
        Mounted(links,true,drive=>
        {
            var first=links.Find("dir/file")!;
            var second=links.Find("hardlink")!;
            Require(first.ObjectId==20 && second.ObjectId==20,"两条硬链接仍指向同一主体");
            Blocked(drive,first);
            Blocked(drive,second);
            CheckFork(drive,links,links.Find("dir/resourcefork")!,"Resource fork data\n"u8.ToArray());
            Require(Digest(PathOn(drive,links.Find(@".fseventsd\fseventsd-uuid")!))==
                "81C56F79F52B9EF794D07BFDEBD111611D8DED0A1BD580E1449C2916B750A12B","健康正文仍能按原摘要读取");
        });
        Require(blockedReads==0,"零引用文件的两个名称均不能触及旧数据块");
        Console.WriteLine("通过  零引用硬链接拒读，其他正文和资源分支正常");
    }
}

using Apfs.Core;
using Apfs.Mount;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ActivityCheck(string root,bool mount)
    {
        var image=File.ReadAllBytes(Path.Combine(root,"sample","Demo.apfs"));
        Require(Convert.ToHexString(SHA256.HashData(image))=="38CC626F9BA930C3F5609B228AE6DCCD7EDBF317608B65C00AA0D863CE8AA679",
            "仅对已知内存示例检查挂载活动");
        MountRuntime.Prepare();
        IdleOnlyDetach();
        ActivityCallbacks(image);
        ResourceActivity(root);
        DeniedActivity(root,mount);
        if(mount)LiveActivity(image);
    }

    static void IdleOnlyDetach()
    {
        var stats=new MountCounters();
        Require(stats.TryOpen() && !stats.TryDrain() && stats.TryBeginRead(),"拒绝卸载时继续接收请求");
        stats.Cleanup();
        Require(!stats.TryDrain() && stats.TryOpen(),"最后一个读取尚未完成");
        stats.EndRead();stats.Cleanup();
        Require(stats.TryDrain() && !stats.TryOpen() && !stats.TryBeginRead() && !stats.TryDrain(),
            "成功卸载前不再接受读取或新打开");
        Parallel.For(0,512,_=>
        {
            var c=new MountCounters();
            bool drained=false,read=false,opened=false;
            Parallel.Invoke(()=>drained=c.TryDrain(),()=>read=c.TryBeginRead(),()=>opened=c.TryOpen());
            if(drained?(read || opened):!(read && opened))throw new Exception("挂载卸载与数据回调互斥失败。");
        });
    }

    // 直接调用托管回调。先加载本机 WinFsp，再解析方法签名中的互操作类型。
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ActivityCallbacks(byte[] image)
    {
        using var source=new BufferSource(image);
        var catalog=Open(source);
        var stats=new MountCounters();
        var fs=new ReadOnlyFileSystem(catalog,1,stats,MountRole.Single);
        const string file=@"\欢迎使用.txt";
        (object Node,object Desc) Handle(string path,uint access=1)
        {
            Require(fs.Open(path,0,access,out var node,out var desc,out _,out _)==0,"模拟打开 "+path);
            return (node,desc);
        }
        byte[] Read((object Node,object Desc) h,ulong offset,int length,bool success=true)
        {
            var buffer=Marshal.AllocHGlobal(Math.Max(length,1));
            try
            {
                int status=fs.Read(h.Node,h.Desc,buffer,offset,(uint)length,out uint n);
                Require((status==0)==success && n==(success?length:0),"模拟读取状态和长度");
                var result=new byte[n];
                Marshal.Copy(buffer,result,0,(int)n);
                return result;
            }
            finally{Marshal.FreeHGlobal(buffer);}
        }
        void Cleanup((object Node,object Desc) h)=>fs.Cleanup(h.Node,h.Desc,null!,0);
        void Close((object Node,object Desc) h)=>fs.Close(h.Node,h.Desc);
        var directory=Handle(@"\");
        var metadata=Handle(file,0x80);
        Require(fs.Open(file,0,2,out _,out _,out _,out _)<0 && stats.Activity==default,"拒写、目录和纯属性查询不计入读取");
        Cleanup(directory);Close(directory);Close(metadata);
        var a=Handle(file);
        var b=Handle(file);
        Read(a,0,0);
        Read(a,ulong.MaxValue,1,false);
        Require(stats.Activity==new MountActivity(0,2,null) && stats.Reads==0 && stats.Errors==0,
            "两个独立打开，空读取和文件末尾不更新活动时间");
        var expected=Contents(catalog,file);
        using var entered=new CountdownEvent(2);
        using var release=new ManualResetEventSlim();
        source.ReadTrace=(offset,_)=>
        {
            if(offset/4096!=130)return;
            entered.Signal();
            if(!release.Wait(TimeSpan.FromSeconds(20)))throw new TimeoutException("并发测试未释放");
        };
        Task<byte[]> Start((object Node,object Desc) h,ulong at)=>Task.Factory.StartNew(()=>Read(h,at,10),
            CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        var first=Start(a,0);var second=Start(b,18);
        try
        {
            Require(entered.Wait(TimeSpan.FromSeconds(10)) && stats.Activity==new MountActivity(2,2,null),
                "两个数据回调仍在等待，尚未返回任何字节");
            long reads=source.Reads;
            for(int i=0;i<1000;i++)Require(stats.Activity==new MountActivity(2,2,null),"稳定采样");
            Require(source.Reads==reads,"采样不访问来源");
        }
        finally{release.Set();}
        Task.WaitAll(first,second);
        source.ReadTrace=null;
        Require(first.Result.AsSpan().SequenceEqual(expected.AsSpan(0,10)) &&
            second.Result.AsSpan().SequenceEqual(expected.AsSpan(18,10)),"并发数据内容");
        Require(stats.Activity is {ActiveReads:0,OpenReadHandles:2,LastReadAgo:not null} &&
            stats.BytesRead==20 && stats.Reads==2 && stats.Errors==0,"成功返回保持原有计数");
        Cleanup(a);Cleanup(a);Close(a);
        Require(stats.Activity.OpenReadHandles==1,"同一打开只扣除一次");
        Close(b);
        Require(stats.Activity.OpenReadHandles==0,"未收到 Cleanup 时由 Close 结束计数");
        var elapsed=stats.Activity.LastReadAgo!.Value;
        long idleReads=source.Reads;
        Require(SpinWait.SpinUntil(()=>stats.Activity.LastReadAgo>=elapsed+TimeSpan.FromMilliseconds(20),2000) &&
            source.Reads==idleReads,"空闲时间单调增加且无轮询读取");

        var compressed=Handle(@"\读取测试\内联压缩.txt");
        Read(compressed,0,1);
        Cleanup(compressed);
        Require(stats.Activity.OpenReadHandles==0 && Read(compressed,1,1).Length==1 && stats.Reads==4,
            "Cleanup 后仍允许系统完成压缩数据读取");
        Close(compressed);
        var bad=Handle(file);
        elapsed=stats.Activity.LastReadAgo!.Value;
        source.ReadTrace=(offset,_)=>{if(offset/4096==130)throw new IOException("模拟介质中断");};
        Read(bad,0,1,false);
        Require(catalog.Faulted && stats.Activity.ActiveReads==0 && stats.Errors==1 && stats.Reads==4 &&
            stats.DeniedDataRequests==0 && stats.LastDataDenial==null &&
            stats.BytesRead==22 && stats.Activity.LastReadAgo>=elapsed,"异常退出回落，不刷新成功时间或字节数");
        fs.Unmounted(null!);
        Cleanup(bad);Close(bad);
        Require(stats.Activity is {ActiveReads:0,OpenReadHandles:0},"卸载后迟到的清理请求不产生负数");
        Console.WriteLine("通过  并发读取、纯属性查询、空闲采样、清理后继续读取、异常退出和关闭计数");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ResourceActivity(string root)
    {
        using var source=new BufferSource(File.ReadAllBytes(Path.Combine(root,"sample","References.apfs")));
        var versions=new Container(source).OpenBest();
        var catalog=versions.Read(versions.Volumes.Last());
        var counters=new MountCounters();
        var fs=new ReadOnlyFileSystem(catalog,2,counters,MountRole.Single,true);
        const string path=@"\打开我.txt:AFP_Resource";
        Require(fs.Open(path,0,1,out var node,out var desc,out var file,out _)==0 &&
            file.FileSize==8 && counters.Activity==new MountActivity(0,1,null),"分支打开计数与主文件长度无关");
        fs.Cleanup(node,desc,null!,0);
        Require(fs.GetFileInfo(node,desc,out var info)==0 && fs.Flush(node,desc,out var after)==0 &&
            info.FileSize==8 && after.FileSize==8 && counters.Activity==default,"清理后仍保留分支信息");
        var buffer=Marshal.AllocHGlobal(8);
        try
        {
            Require(fs.Read(node,desc,buffer,0,8,out var n)==0 && n==8 && Marshal.PtrToStringUTF8(buffer,8)=="Mac data",
                "清理后的读取不会误用正文");
            Require(counters.Activity is {ActiveReads:0,OpenReadHandles:0,LastReadAgo:not null} &&
                counters.Reads==1 && counters.BytesRead==8 && counters.Errors==0,"独立分支读取计入实际数据");
        }
        finally{Marshal.FreeHGlobal(buffer);fs.Close(node,desc);}
        Require(fs.Open(path,0,0x80000000,out node,out desc,out _,out _)==0,"按通用读取权限打开分支");
        Require(fs.Open(path,0,1,out var otherNode,out var otherDesc,out _,out _)==0 &&
            counters.Activity.OpenReadHandles==2,"两次独立打开分支");
        Parallel.Invoke(()=>fs.Cleanup(node,desc,null!,0),()=>fs.Close(node,desc));
        Require(counters.Activity.OpenReadHandles==1,"清理并发关闭时不会误扣另一次打开");
        fs.Close(otherNode,otherDesc);
        Require(counters.Activity.OpenReadHandles==0,"分支关闭计数归零");
        Require(counters.DeniedDataRequests==0 && counters.LastDataDenial==null,"正常访问独立分支不产生拒读");

        // Simulate a policy change after a successful open on this in-memory tree.
        // A real Session forbids changing the allocation review while mounted.
        Require(fs.Open(path,0,1,out node,out desc,out _,out _)==0,"模拟限制前打开分支");
        var entry=(Entry)node;
        entry.Problem="模拟主文件受限";
        try
        {
            Require(fs.Read(node,desc,0,0,1,out uint n)==CorruptFile && n==0 &&
                counters.DeniedDataRequests==1 && counters.LastDataDenial==MountDataDenial.ResourceRead,
                "分支读取回调受限");
            Require(fs.Open(path,0,1,out _,out _,out _,out _)==MissingName && counters.DeniedDataRequests==1,
                "正文受限时不推断资源分支的独立性");
        }
        finally{fs.Close(node,desc);}
        entry.Problem=null;
        entry.Attributes=[new MacAttribute(MacAttribute.ResourceName,8,null,"模拟资源分支受限")];
        byte[] descriptor=null!;
        Require(fs.GetSecurityByName(path,out _,ref descriptor)==MissingName &&
            fs.Open(path,0,0x80,out _,out _,out _,out _)==MissingName &&
            fs.Open(path+".missing",0,1,out _,out _,out _,out _)==MissingName &&
            fs.Open(@"\二段.bin:AFP_Resource",0,1,out _,out _,out _,out _)==MissingName &&
            counters.DeniedDataRequests==1,"安全、属性及不存在的分支探测不重复计数");
        var disabledCounters=new MountCounters();
        var disabled=new ReadOnlyFileSystem(catalog,3,disabledCounters,MountRole.Single);
        Require(disabled.Open(path,0,1,out _,out _,out _,out _)==MissingName &&
            disabledCounters.DeniedDataRequests==0,"禁用命名流不可见，不计入拒读");
        Require(fs.Open(path.ToLowerInvariant(),0,1,out _,out _,out _,out _)==MissingName &&
            counters.DeniedDataRequests==2 && counters.LastDataDenial==MountDataDenial.ResourceOpen &&
            counters.Errors==0 && counters.LastError==null && counters.Reads==1 && counters.BytesRead==8,
            "已知受限资源分支保持不可见，单独统计数据打开请求");
        Console.WriteLine("通过  资源分支清理后的长度和数据、并发关闭、分支拒读及未提供流的排除");
    }

    const int CorruptFile=unchecked((int)0xC0000102),MissingName=unchecked((int)0xC0000034);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void DeniedActivity(string root,bool mount)
    {
        var image=File.ReadAllBytes(Path.Combine(root,"sample","AllocationConflicts.apfs"));
        Require(Convert.ToHexString(SHA256.HashData(image))=="3A4A62D3C64133FD8506B527B2C30AD62C594ECA0DD4FC2D3A04A61CDAB05B84",
            "拒读计数使用已知合成镜像");
        using var source=new BufferSource(image);
        var view=new Container(source).OpenBest();
        var tree=view.Read(view.Volumes.Single());
        var review=view.CheckSpace(tree);
        var blocked=tree.Root.Descendants().Where(e=>e.Kind==EntryKind.File && !e.Readable).ToArray();
        Require(review.BlockedFiles==4 && blocked.Length==4,"四项正文因分配冲突受限");
        var counters=new MountCounters();
        var fs=new ReadOnlyFileSystem(tree,4,counters,MountRole.Single);
        string path=blocked[0].Path;
        byte[] descriptor=null!;
        Require(fs.GetSecurityByName(path,out _,ref descriptor)==0,"受限文件可查安全信息");
        Require(fs.Open(path,0,0x80,out var node,out var desc,out _,out _)==0,"受限文件可查属性");
        Require(fs.Open(@"\",0,1,out var dir,out var dirDesc,out _,out _)==0,"列目录权限与正文读取共用一位");
        fs.Close(dir,dirDesc);
        Require(fs.Open(path,0,3,out _,out _,out _,out _)<0 &&
            fs.Open(path,0,0x21,out _,out _,out _,out _)<0 &&
            fs.Open(path+".missing",0,1,out _,out _,out _,out _)==MissingName &&
            counters.DeniedDataRequests==0 && counters.LastDataDenial==null,"目录、属性、拒写、拒执行和缺名不计拒读");
        Require(fs.Read(node,desc,0,0,0,out _)==CorruptFile && counters.DeniedDataRequests==0 &&
            fs.Read(node,desc,0,0,1,out var n)==CorruptFile && n==0 && counters.DeniedDataRequests==1 &&
            counters.LastDataDenial==MountDataDenial.FileRead,"仅非空受限读取计一次");
        fs.Close(node,desc);
        Parallel.For(0,256,i=>
        {
            uint access=i%2==0?1u:0x80000000u;
            Require(fs.Open(blocked[i%4].Path,0,access,out _,out _,out _,out _)==CorruptFile,"并发拒读保持状态码");
        });
        Require(counters.DeniedDataRequests==257 && counters.LastDataDenial==MountDataDenial.FileOpen &&
            counters.Errors==0 && counters.LastError==null && counters.Reads==0 && counters.BytesRead==0 &&
            counters.Activity==default && !tree.Faulted,"并发逐请求计数与异常、活动和成功字节独立");
        Console.WriteLine("通过  257 次正文拒读回调，独立于目录、属性、写入、执行、未知名称及异常");
        if(!mount)return;
        char letter=TemporaryLetter();
        using(var drive=DriveMount.Start(tree,letter,true))
        {
            drive.Check();
            foreach(var entry in blocked)
            {
                string target=letter+":"+entry.Path;
                Require(File.GetAttributes(target).HasFlag(FileAttributes.Offline),"受限项保留脱机标记");
                long before=drive.Counters.DeniedDataRequests;
                using var handle=OpenMetadata(target,1,7,0,3,0,0);
                int error=Marshal.GetLastPInvokeError();
                Require(handle.IsInvalid && error==1392 && drive.Counters.DeniedDataRequests>before,
                    $"Windows 拒读与回调计数一致，错误 {error}");
            }
            Require(drive.Counters.Errors==0 && !tree.Faulted,"局部拒读不会导致来源异常");
            Console.WriteLine($"通过  四次 Windows 拒读请求，盘符累计 {drive.Counters.DeniedDataRequests} 次拒读回调");
        }
        Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"拒读测试盘符释放");
    }

    static void LiveActivity(byte[] image)
    {
        using var source=new BufferSource(image);
        var catalog=Open(source);
        char letter=TemporaryLetter();
        using var drive=DriveMount.Start(catalog,letter);
        var counters=drive.Counters;
        string file=drive.Root+"欢迎使用.txt";
        using(var first=File.OpenRead(file))
        using(var second=File.OpenRead(file))
        {
            Require(counters.Activity.OpenReadHandles>=2,"两个 WinFsp 读取句柄");
            using var entered=new ManualResetEventSlim();
            using var release=new ManualResetEventSlim();
            source.ReadTrace=(offset,_)=>
            {
                if(offset/4096!=130)return;
                entered.Set();
                if(!release.Wait(TimeSpan.FromSeconds(20)))throw new TimeoutException("挂载测试未释放");
            };
            var pending=Task.Run(first.ReadByte);
            try
            {
                Require(entered.Wait(TimeSpan.FromSeconds(10)) && counters.Activity.ActiveReads>0,"实际挂载读取中");
            }
            finally{release.Set();}
            Require(pending.Result==image[130*4096] && second.ReadByte()==pending.Result,"实际挂载数据相符");
            source.ReadTrace=null;
        }
        Require(SpinWait.SpinUntil(()=>counters.Activity is {ActiveReads:0,OpenReadHandles:0,LastReadAgo:not null},5000) &&
            counters.Reads>0 && counters.Errors==0,"实际读取和清理完成");
        using(var held=File.OpenRead(file))
        {
            Require(counters.Activity.OpenReadHandles>0,"中断前句柄仍打开");
            catalog.Invalidate(new IOException("模拟来源断开"));
            Require(SpinWait.SpinUntil(()=>!drive.IsMounted && DriveLetters.Free(letter),6000),
                "存在读取句柄时仍可强制停读和卸载");
        }
        Require(counters.Activity is {ActiveReads:0,OpenReadHandles:0},"强制卸载后计数归零");
        Console.WriteLine($"通过  WinFsp 读取、释放和强制停读，已释放盘符 {letter}");
    }
}

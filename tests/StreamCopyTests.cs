using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern bool CopyFileW(string source,string target,bool failIfExists);

    // 仅给已核对摘要的合成镜像内存副本添加三条内联属性，保留文件编号和正文。
    // 按倒序在每个 inode 后插入属性，后续插入点的序号保持不变。
    static void AddDemoStreams(byte[] image)
    {
        void Insert(int slot,ulong id,ReadOnlySpan<byte> name,ReadOnlySpan<byte> data)
        {
            var leaf=image.AsSpan(29*4096,4096);
            int n=ReadInt32LittleEndian(leaf[36..]),table=ReadUInt16LittleEndian(leaf[42..]);
            int keys=ReadUInt16LittleEndian(leaf[44..]),free=ReadUInt16LittleEndian(leaf[46..]);
            int at=56+8*slot,inode=56+table+ReadUInt16LittleEndian(leaf[(at-8)..]);
            int end=56+table+keys,value=end+free-4-data.Length;
            int key=end+8,length=10+name.Length;
            Require(table==8*n && key+length<=value && ReadUInt64LittleEndian(leaf[inode..])==(3UL<<60|id),
                "内存样本目录页的插入位置和空间");
            leaf[at..end].CopyTo(leaf[(at+8)..]);
            WriteInt32LittleEndian(leaf[36..],n+1);
            WriteUInt16LittleEndian(leaf[42..],(ushort)(table+8));
            WriteUInt16LittleEndian(leaf[44..],(ushort)(keys+length));
            WriteUInt16LittleEndian(leaf[46..],(ushort)(value-key-length));
            WriteUInt16LittleEndian(leaf[at..],(ushort)keys);
            WriteUInt16LittleEndian(leaf[(at+2)..],(ushort)length);
            WriteUInt16LittleEndian(leaf[(at+4)..],(ushort)(4096-value));
            WriteUInt16LittleEndian(leaf[(at+6)..],(ushort)(4+data.Length));
            WriteUInt64LittleEndian(leaf[key..],4UL<<60|id);
            WriteUInt16LittleEndian(leaf[(key+8)..],(ushort)name.Length);
            name.CopyTo(leaf[(key+10)..]);
            WriteUInt16LittleEndian(leaf[value..],2);
            WriteUInt16LittleEndian(leaf[(value+2)..],(ushort)data.Length);
            data.CopyTo(leaf[(value+4)..]);
        }
        Insert(33,46,"com.apple.ResourceFork\0"u8,"只有分支，没有正文"u8);
        Insert(31,45,"AFP_Resource\0"u8,"普通同名属性"u8);
        Insert(21,40,"com.apple.ResourceFork\0"u8,"普通文件的资源分支\0"u8);
        var index=image.AsSpan(28*4096,4096);
        var page=image.AsSpan(29*4096,4096);
        WriteInt64LittleEndian(index[^16..],ReadInt32LittleEndian(page[36..]));
        FixtureChecksum(page);
        FixtureChecksum(index);
    }

    static void StreamCopyChecks(string root)
    {
        string path=Path.Combine(root,"sample","DemoTimeline.apfs");
        const string pin="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
        var demo=File.ReadAllBytes(path);
        Require(Convert.ToHexString(SHA256.HashData(demo))==pin,"已核对双版本演示卷");
        AddDemoStreams(demo);
        var before=SHA256.HashData(demo);
        using var session=new Session(new BufferSource(demo),"example","example");
        var view=session.Inspect(session.Layout.Single());
        session.Read(view.Selection.Volumes.Single());
        var pair=session.CompareVersions(16);
        var tree=pair.CurrentTree;
        Entry[] files=[tree.Find("欢迎使用.txt")!,tree.Find(@"项目资料\空文件.txt")!,tree.Find(@"项目资料\备忘录.txt")!];
        Require(!tree.NeedsAttention && files[0] is {Length:>0,Resource.Readable:true} &&
            files[1] is {Length:0,Resource.Readable:true} && files[2].Resource==null &&
            files[2].Attributes.Single().Name=="AFP_Resource","两条资源分支和一条同名普通属性");
        var letters=DriveLetters.Choices();
        Require(letters.Count>=2,"静默复制测试需要两个空闲盘符");
        string helper=Path.GetFullPath(Path.Combine(root,"shell-lab","ShellProbe.exe"));
        Require(File.Exists(helper) && (File.GetAttributes(helper)&FileAttributes.ReparsePoint)==0,
            "请先用 tools/build-shell.py 构建静默复制测试程序");
        foreach(bool enabled in new[]{false,true})
        {
            string run=Path.GetFullPath(Path.Combine(root,"shell-check",Guid.NewGuid().ToString("N")));
            for(var dir=new DirectoryInfo(run);dir!=null;dir=dir.Parent)
                Require(!dir.Exists || (dir.Attributes&FileAttributes.ReparsePoint)==0,"测试目录不能使用重定向路径");
            Require(!Directory.Exists(run) && !File.Exists(run) &&
                new DriveInfo(Path.GetPathRoot(run)!) is {DriveType:DriveType.Fixed,DriveFormat:"NTFS"},"全新本地 NTFS 目录");
            foreach(var name in new[]{"current","reference","native","managed"})
                Directory.CreateDirectory(Path.Combine(run,name));
            Console.WriteLine($"命名流{(enabled?"开启":"关闭")}，复制目录 {run}");
            using(var current=DriveMount.Start(tree,letters[0],false,MountRole.Current,enabled))
            using(var older=DriveMount.Start(pair.ReferenceTree,letters[1],true,MountRole.Reference,enabled))
            {
                current.Check();older.Check();
                foreach(var e in files)
                {
                    string source=current.Letter+":"+e.Path;
                    Require(CopyFileW(source,Path.Combine(run,"native",e.Name),true),"CopyFileW 复制 "+e.Name);
                    File.Copy(source,Path.Combine(run,"managed",e.Name),false);
                }
                string other=current.Letter+":"+files[1].Path;
                bool copied=CopyFileW(other,Path.Combine(run,"native",files[0].Name),true);
                int error=Marshal.GetLastWin32Error();
                Require(!copied && error is 80 or 183,$"CopyFileW 拒绝覆盖，错误 {error}");
                Reject<IOException>(()=>File.Copy(other,Path.Combine(run,"managed",files[0].Name),false),"File.Copy 拒绝覆盖");
                RunStreamShell(helper,run,current,older);
                current.Check();older.Check();
                Require(current.Counters.Errors==0 && older.Counters.Errors==0,"静默复制期间挂载正常");
            }
            Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letters[0]) && DriveLetters.Free(letters[1]),5000),
                "静默复制后释放两个盘符");
            foreach(string name in new[]{"native","managed","current","reference"})
            {
                bool shell=name is "current" or "reference";
                var source=name=="reference"?pair.ReferenceTree:tree;
                var items=shell?source.Root.Descendants().ToArray():files;
                string target=Path.Combine(run,name);
                Require(Directory.GetFileSystemEntries(target,"*",SearchOption.AllDirectories).Length==items.Length,
                    "目标项目数量一致，没有额外副本 "+name);
                int forks=0;
                foreach(var e in items)
                {
                    string dest=Path.Combine(target,shell?e.Path.TrimStart('\\'):e.Name);
                    Require((File.GetAttributes(dest)&FileAttributes.ReparsePoint)==0,"复制目标为实际文件或目录");
                    if(e.IsFolder){Require(Directory.Exists(dest),"目录已复制");continue;}
                    Require(File.ReadAllBytes(dest).SequenceEqual(Contents(source,e.Path)),"卸载后核对正文 "+dest);
                    if(enabled && e.Resource is {Readable:true} fork)
                    {
                        StreamList(dest,("::$DATA",e.Length),(":AFP_Resource:$DATA",fork.Length));
                        byte[] expected=new byte[fork.Length];
                        source.Read(e,0,expected,fork);
                        Require(File.ReadAllBytes(dest+":AFP_Resource").SequenceEqual(expected),"卸载后核对分支 "+dest);
                        forks++;
                    }
                    else
                    {
                        StreamList(dest,("::$DATA",e.Length));
                        MissingStream(dest+":AFP_Resource");
                    }
                }
                Require(forks==(enabled && name!="reference"?2:0),"仅复制已启用的独立资源分支");
                Console.WriteLine($"通过  {name} 卸载后核对了 {items.Length} 个项目，包含 {forks} 条资源分支");
            }
        }
        Require(before.SequenceEqual(SHA256.HashData(demo)) && Digest(path)==pin,"两次复制后内存测试卷与原始样本均未改变");
    }

    static void RunStreamShell(string helper,string run,DriveMount current,DriveMount older)
    {
        var start=new ProcessStartInfo(helper)
        {
            CreateNoWindow=true,UseShellExecute=false,WorkingDirectory=run,RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(var drive in new[]{current,older})
        {
            start.ArgumentList.Add(drive.Letter.ToString());
            start.ArgumentList.Add(drive.Serial.ToString(CultureInfo.InvariantCulture));
        }
        using var client=Process.Start(start)??throw new IOException("未能启动静默复制测试程序。");
        var output=client.StandardOutput.ReadToEndAsync();
        var errors=client.StandardError.ReadToEndAsync();
        if(!client.WaitForExit(90_000))
        {
            if(!client.HasExited){client.Kill();client.WaitForExit();}
            throw new TimeoutException("静默复制超时。");
        }
        Require(client.ExitCode==0,"静默复制失败 "+output.Result+errors.Result);
    }
}

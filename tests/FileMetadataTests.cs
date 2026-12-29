using Apfs.Core;
using Apfs.Mount;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
namespace Apfs.Tests;

internal static partial class Suite
{
    [StructLayout(LayoutKind.Sequential)]
    struct WinTimes
    {
        public long Created,Accessed,Modified,Changed;
        public uint Attributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct WinInfo
    {
        public uint Flags,CreationLo,CreationHi,AccessLo,AccessHi,WriteLo,WriteHi,Volume,LengthHi,LengthLo,Links,IdHi,IdLo;
        public readonly ulong Identity=>((ulong)IdHi<<32)|IdLo;
    }
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandle",SetLastError=true)]
    static extern bool WinIdentity(SafeFileHandle handle,out WinInfo info);
    [DllImport("kernel32.dll",EntryPoint="GetFileInformationByHandleEx",SetLastError=true)]
    static extern bool WinTimesAt(SafeFileHandle handle,int type,out WinTimes info,uint capacity);
    [DllImport("kernel32.dll",EntryPoint="CreateFileW",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    static extern SafeFileHandle OpenMetadata(string path,uint access,uint share,IntPtr security,uint disposition,uint flags,IntPtr template);

    public static void MetadataChecks(string root,bool mount)
    {
        string image=Path.Combine(root,"sample","Metadata.apfs");
        const string pin="30551A94D9B85029301C85797088D26A024FD929A9C79BAD10F67511D48E59FA";
        var bytes=File.ReadAllBytes(image);
        Require(Convert.ToHexString(SHA256.HashData(bytes))==pin,"known metadata image");
        using var input=new BufferSource(bytes);
        int payloadCalls=0;
        input.ReadTrace=(offset,length)=>
        {
            if(offset<66*4096 && offset+length>64*4096)Interlocked.Increment(ref payloadCalls);
        };
        var catalog=Open(input);
        var first=catalog.Find(@"拍摄\母片.raw")!;
        var second=catalog.Find(@"精选\入选.raw")!;
        var third=catalog.Find("原片.raw")!;
        var other=catalog.Find("相同内容.raw")!;
        var zero=catalog.Find("无时间.txt")!;
        var near=catalog.Find("观察.txt")!;
        Require(!catalog.NeedsAttention && catalog.Stats is
            {VisibleFiles:6,DistinctVisibleFiles:4,MultiNameFiles:1,AdditionalNames:2,DifferentLinkCounts:1},
            "visible path and inode counts "+catalog.Stats);
        Require(catalog.Root.Inode is {ChildCount:6,LinkCount:null,ModeOctal:"040755"} &&
            catalog.Root.FileNames.Count==0 && !catalog.Root.LinkCountDiffers,"directory child/link union");
        var record=first.Inode!;
        Require(record is {Owner:501,Group:20,Permissions:"0644",ModeOctal:"100644",BsdFlags:0x8000,WriteGeneration:0x89abcdef,
                LinkCount:3,ChildCount:null} && ReferenceEquals(record,second.Inode),"independent native metadata");
        Require(record.Created.IsoUtc=="2021-01-01T00:00:00.123456789Z" &&
            record.Modified.IsoUtc=="2022-01-01T00:00:01.987654321Z" &&
            record.Changed.IsoUtc=="2023-01-01T00:00:02.111222333Z" &&
            record.Accessed.IsoUtc=="2024-01-01T00:00:03.999888777Z","distinct UTC timestamps with nanosecond digits");
        Require(first.FileNames.Count==3 && first.FileNames.ToHashSet().SetEquals([first,second,third]) &&
            !first.LinkCountDiffers && ReferenceEquals(first.FileNames,second.FileNames) &&
            ReferenceEquals(second.FileNames,third.FileNames),"same object, 3 observed paths and no copies of the path list");
        Require(!first.FileNames.Contains(other) && other.FileNames.Single()==other &&
            other.VisibleNames==1 && other.Inode?.LinkCount==1,"different object excluded");
        Require(near.LinkCountDiffers && near.VisibleNames==1 && near.Inode?.LinkCount==4 && near.FileNames.Count==1,
            "reported count does not invent paths");
        Require(near.Inode!.Created.IsoUtc=="1969-12-31T23:59:59.999999999Z" &&
            near.CreatedUtc==DateTime.UnixEpoch.AddTicks(-1) && near.Inode.Created.RawHex=="FFFFFFFFFFFFFFFF" &&
            near.ModifiedUtc==DateTime.UnixEpoch && near.ChangedUtc==DateTime.UnixEpoch.AddTicks(1) &&
            near.AccessedUtc==near.ChangedUtc,"signed epoch and correct rounding");
        Require(zero.CreatedUtc==null && zero.ModifiedUtc==null && zero.ChangedUtc==null &&
            zero.AccessedUtc==null && zero.Inode!.Created.IsoUtc==null && zero.Inode.Accessed.RawHex=="0000000000000000",
            "unspecified timestamp words retained");
        Require(new InodeTime(0x8000000000000000).IsoUtc=="1677-09-21T00:12:43.145224192Z" &&
            new InodeTime(long.MaxValue).IsoUtc=="2262-04-11T23:47:16.854775807Z","nanosecond bounds");
        Require(payloadCalls==0,"metadata retrieval without reads of either fixture payload");
        Require(catalog.ComputeHash(other)==catalog.ComputeHash(first),"separate objects carry identical bytes");
        Require(payloadCalls>=2,"positive control for the exact extent instrumentation");
        Console.WriteLine("PASS  four timestamps, exact ns + signed bounds, ownership and distinct counts, 3 names, same-byte independent file");
        if(!mount)return;
        char letter=TemporaryLetter();
        using(var drive=DriveMount.Start(catalog,letter))
        {
            drive.Check();
            var a=CheckMountedInfo(drive,first);
            var b=CheckMountedInfo(drive,second);
            var c=CheckMountedInfo(drive,third);
            var different=CheckMountedInfo(drive,other);
            Require(a.Identity==b.Identity && b.Identity==c.Identity && a.Identity!=different.Identity && a.Volume==b.Volume,
                "Win32 object IDs agree with ordinary file identity");
            CheckMountedInfo(drive,catalog.Find("拍摄")!);
            CheckMountedInfo(drive,zero);
            CheckMountedInfo(drive,near);
            var info=new DirectoryInfo(drive.Root).GetFiles("原片.raw").Single();
            Require(info.CreationTimeUtc==first.CreatedUtc && info.LastWriteTimeUtc==first.ModifiedUtc &&
                info.LastAccessTimeUtc==first.AccessedUtc,"directory enumeration timestamps");
            Require(Digest(info.FullName).Equals(catalog.ComputeHash(first),StringComparison.OrdinalIgnoreCase),"read after attribute query");
            CheckMountedInfo(drive,first);
            Require(drive.Counters.Errors==0,"metadata calls do not trigger read errors");
            Console.WriteLine($"PASS  Win32 FILE_BASIC_INFO + BY_HANDLE_FILE_INFORMATION + enumeration. Visible links 3, Windows reports {a.Links}");
        }
        Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"metadata mount released");
        Require(Digest(image)==pin,"metadata fixture unchanged");
    }
    static WinInfo CheckMountedInfo(DriveMount drive,Entry e)
    {
        string path=Path.Combine(drive.Root,e.Path.TrimStart('\\'));
        using var h=OpenMetadata(path,0x80,7,IntPtr.Zero,3,0x02000000,IntPtr.Zero);
        Require(!h.IsInvalid,"open read-attributes handle "+Marshal.GetLastWin32Error());
        Require(WinTimesAt(h,0,out var t,(uint)Marshal.SizeOf<WinTimes>()),"basic info "+Marshal.GetLastWin32Error());
        Require(WinIdentity(h,out var ident),"file identity "+Marshal.GetLastWin32Error());
        static long Want(DateTime? time)=>time?.ToFileTimeUtc()??0;
        Require(t.Created==Want(e.CreatedUtc) && t.Modified==Want(e.ModifiedUtc) && t.Accessed==Want(e.AccessedUtc) &&
            t.Changed==Want(e.ChangedUtc),$"time query {e.ObjectId} got {t.Created} {t.Modified} {t.Accessed} {t.Changed}");
        Require(ident.Identity==e.ObjectId && ident.Links==1 && (t.Attributes&1)!=0,
            $"WinFsp 2.2 identity and read-only status, expected {e.ObjectId}, got {ident.Identity} links {ident.Links}");
        return ident;
    }
}

using Apfs.Core;
using Apfs.Export;
using Apfs.Mount;
using Apfs.Reader;
using System.Text;
namespace Apfs.Tests;

internal static partial class Suite
{
    static string Plist(long size=4096,long band=512)=>FormattableString.Invariant($"""
        <?xml version="1.0"?>
        <plist version="1.0"><dict>
        <key>band-size</key><integer>{band}</integer>
        <key>bundle-backingstore-version</key><integer>1</integer>
        <key>diskimage-bundle-type</key><string>com.apple.diskimage.sparsebundle</string>
        <key>size</key><integer>{size}</integer>
        </dict></plist>
        """);
    static string AddMember(string root,string name,ReadOnlySpan<byte> data)
    {
        string path=Path.Combine(root,name);
        using var f=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        f.Write(data);
        return path;
    }
    static string MakeBundle(string root,long size=4096,long band=512)
    {
        string sub=Path.Combine(root,Guid.NewGuid().ToString("N")+".sparsebundle");
        Directory.CreateDirectory(Path.Combine(sub,"bands"));
        AddMember(sub,"Info.plist",Encoding.UTF8.GetBytes(Plist(size,band)));
        return sub;
    }
    static void BadBundleLayouts(string scratch)
    {
        string input=Plist();
        static void Invalid(byte[] data)
        {
            try{BundleLayout.Parse(data);}
            catch(Exception e)when(e is InvalidDataException or NotSupportedException)
            {Require(true,"blocked malformed plist");return;}
            throw new Exception("accepted unsupported sparse bundle layout");
        }
        foreach(var xml in new[]{
            "", "<plist/>", "bplist00",input+"xx",input[..^8],
            input.Replace("band-size","size"),input.Replace("band-size","band-path"),
            input.Replace("sparsebundle","encrypted"),input.Replace(">1<",">2<"),
            input.Replace("<dict>","<dict attr='x'>"),input.Replace("<dict>","<dict xmlns='x'>"),
            input.Replace("<key>size","<key a='1'>size"),input.Replace("<integer>512","<integer><integer>512</integer>"),
            input.Replace("512","&ext;").Replace("<plist","<!DOCTYPE plist [<!ENTITY ext '512'>]><plist"),
            input.Replace("512","9223372036854775808"),Plist(0),Plist(-512),Plist(1),Plist(512,-512),Plist(4096,0),
            Plist(513),Plist(1024,513),input.Replace("4096","+4096"),input.Replace("4096","0x1000"),
            input.Replace("</dict>","<key>size</key><integer>4096</integer></dict>")})
            Invalid(Encoding.UTF8.GetBytes(xml));
        Invalid(new byte[65537]);
        Require(BundleLayout.Parse(Encoding.UTF8.GetBytes(Plist(1536,1024))) is {Count:2,Size:1536,Band:1024},
            "last partial band");
        foreach(var name in new[]{"token","lock"})
        {
            string directory=MakeBundle(scratch);
            AddMember(directory,name,[1,2,3]);
            Reject<NotSupportedException>(()=>new SparseBundle(directory).Dispose(),"unknown protection state");
        }
        string different=MakeBundle(scratch);
        AddMember(different,"Info.bckup",Encoding.UTF8.GetBytes(Plist(8192)));
        Reject<InvalidDataException>(()=>new SparseBundle(different).Dispose(),"contradictory plist");
        foreach(string name in new[]{"8","00","A","a","fff","0x3","g","0.other","-1","0123456789abcdef0",
            "ffffffffffffffff","7fffffffffffffff","0·","3D","desktop.ini","._0","全"})
        {
            string directory=MakeBundle(scratch);
            AddMember(directory,@"bands\"+name,[1,2,3]);
            Reject<InvalidDataException>(()=>new SparseBundle(directory).Dispose(),"unexpected band name "+name);
        }
        string extra=MakeBundle(scratch);
        AddMember(extra,@"bands\0",new byte[513]);
        Reject<InvalidDataException>(()=>new SparseBundle(extra).Dispose(),"oversized band");
        string folder=MakeBundle(scratch);
        Directory.CreateDirectory(Path.Combine(folder,"bands","1"));
        Reject<InvalidDataException>(()=>new SparseBundle(folder).Dispose(),"unexpected band directory");
        string off=MakeBundle(scratch);
        string offFile=AddMember(off,@"bands\0",[9,2]);
        File.SetAttributes(offFile,FileAttributes.Offline);
        Require((File.GetAttributes(offFile)&FileAttributes.Offline)!=0,"offline branch");
        Reject<InvalidDataException>(()=>new SparseBundle(off).Dispose(),"offline band");
        var linked=MakeBundle(scratch);
        var target=AddMember(linked,@"bands\6",[1,2,3]);
        Require(LocalHardLink(Path.Combine(linked,"second"),target,IntPtr.Zero),"linked source fixture");
        using(var pack=new SparseBundle(linked))
        {
            Reject<IOException>(()=>pack.Read(6*512+10,new byte[1]),"short tail of a linked file");
            Reject<IOException>(()=>pack.Read(0,new byte[1]),"cannot continue after linked member");
            Require(pack.Failed,"member failure is permanent");
        }
        string locked=MakeBundle(scratch);
        string path=AddMember(locked,@"bands\3",[9,2]);
        using(var held=new FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        using(var pack=new SparseBundle(locked))
        {
            Require(pack.OpenBands==0,"inventory is metadata-only");
            Reject<IOException>(()=>pack.Read(3*512,new byte[1]),"unavailable assigned band");
            Require(pack.Failed,"content access denied stops the whole source");
        }
        Reject<IOException>(()=>new OutputDirectory(folder).Dispose(),"no writes in a bundle");
        Reject<IOException>(()=>new OutputDirectory(Path.Combine(folder,"bands")).Dispose(),"no writes in descendants");
        Console.WriteLine("PASS  XML, contradictory backup, token/lock, invalid names, output, offline, hardlink and sharing failures");
    }

    static void ChangingBundle(string folder,string scratch,bool mount)
    {
        string empty=MakeBundle(scratch);
        using(var pack=new SparseBundle(empty))
        {
            var window=new byte[4096];
            Array.Fill(window,(byte)8);
            pack.Read(0,window);
            Require(!window.AsSpan().ContainsAnyExcept((byte)0) && pack.Details.AbsentBytes==4096 &&
                pack.OpenBands==0 && !pack.Details.HasBackup,"valid empty bands directory");
            AddMember(empty,@"bands\6",[0x4c]);
            Reject<IOException>(()=>pack.Read(3072,window[..1]),"late member cannot be silently returned as zero");
            Require(pack.Failed,"changed membership retires view");
        }
        string metadata=MakeBundle(scratch);
        using(var pack=new SparseBundle(metadata))
        {
            AddMember(metadata,"token",[0xFF]);
            Reject<IOException>(()=>pack.Read(0,new byte[1]),"new protection marker");
        }
        string modified=MakeBundle(scratch);
        string file=AddMember(modified,@"bands\5",[3,4]);
        using(var pack=new SparseBundle(modified))
        {
            File.SetLastWriteTimeUtc(file,DateTime.UtcNow.AddDays(-3));
            Reject<IOException>(()=>pack.Read(5*512,new byte[1]),"unopened member metadata changed");
        }
        string check=MakeBundle(scratch);
        AddMember(check,@"bands\3",[0x0A,0x0B]);
        using(var pack=new SparseBundle(check))
        {
            bool touched=false;
            Reject<IOException>(()=>ImageVerification.Run(pack,default,new OnLocalProgress(_=>
            {
                if(!touched){touched=true;AddMember(check,@"bands\2",[0xAA]);}
            })),"no digest for changed components");
            Require(touched && pack.Failed,"retire interrupted digest view");
        }
        if(mount)
        {
            string input=Path.Combine(folder,"Timeline.sparsebundle");
            string demo=Path.Combine(scratch,"Mounted.sparsebundle");
            Directory.CreateDirectory(Path.Combine(demo,"bands"));
            foreach(string name in new[]{"Info.plist","Info.bckup","lock","token",@"bands\0",@"bands\1",
                @"bands\4",@"bands\5",@"bands\6",@"bands\8",@"bands\9",@"bands\a"})
                File.Copy(Path.Combine(input,name),Path.Combine(demo,name),false);
            using var session=Session.Image(demo+Path.DirectorySeparatorChar);
            Require(session.CheckImage().LogicalSha256==TimelineLogical,"mounted bundle precondition");
            var view=session.Inspect(session.Layout.Single());
            var cat=session.Read(view.Selection.Volumes.Single());
            char letter=TemporaryLetter();
            using var signaled=new ManualResetEventSlim(false);
            int notified=0;
            session.Error+=_=>{Interlocked.Increment(ref notified);signaled.Set();};
            using var drive=session.Attach(letter);
            Require(File.Exists(Path.Combine(letter+@":\","欢迎使用.txt")),"mounted bundle in Windows");
            Denied(()=>File.Open(Path.Combine(demo,@"bands\0"),FileMode.Open,FileAccess.Write,FileShare.ReadWrite).Dispose(),
                "deny concurrent writer to pinned band");
            AddMember(demo,@"bands\2",[0xBC]);
            Require(signaled.Wait(8000),"idle bundle change signaled without calling Verify");
            Require(cat.Faulted && session.Failed && session.ImageCheck==null &&
                SpinWait.SpinUntil(()=>!drive.IsMounted && DriveLetters.Free(letter),8000),
                "withdraw mount and clear completed image digest after change");
            Reject<IOException>(()=>cat.Verify(),"bundle membership change invalidates APFS session");
            Require(notified==1,"idle withdrawal delivered once");
        }
        Console.WriteLine($"PASS  empty set, created member, marker, timestamp, transfer interruption, mount withdrawal {mount}");
    }
    static void IdleBundles(string folder,string scratch,bool mount)
    {
        string Fresh()
        {
            string path=MakeBundle(scratch,4194304,4194304);
            AddMember(path,@"bands\0",File.ReadAllBytes(Path.Combine(folder,"..","sample","DemoTimeline.apfs")));
            return path;
        }
        string source=Fresh();
        Reject<InvalidDataException>(()=>Session.Image(Path.Combine(source,@"bands\0")).Dispose(),
            "never reinterpret a single bundle member as the whole image");
        int baseline=BundleMonitor.Active;
        for(int n=0;n<64;n++)
        {
            Require(BundleMonitor.Active==baseline,"no monitoring thread survives owner disposal");
            using var close=Session.Image(source);
            Require(!close.Failed && close.Layout.Count==1,"rapid monitor startup and clean retirement");
        }
        using(var signaled=new ManualResetEventSlim(false))
        using(var session=Session.Image(source))
        {
            session.Error+=_=>signaled.Set();
            Require(session.CheckImage().LogicalSha256==TimelineLogical,"digest before catalog");
            AddMember(source,"token",[1]);
            Require(signaled.Wait(6000) && session.Failed && session.ImageCheck==null,
                "idle metadata change while no catalog is active");
            Reject<IOException>(()=>session.Inspect(session.Layout.Single()),"no preview on an invalidated bundle");
        }
        if(mount)
        {
            string path=Fresh();
            using var session=Session.Image(path);
            var view=session.Inspect(session.Layout.Single());
            var original=session.Read(view.Selection.Volumes.Single());
            var pair=session.CompareVersions(16);
            char a=TemporaryLetter(),b=DriveLetters.Choices().First(c=>c!=a);
            using var removed=new ManualResetEventSlim(false);
            session.Unmounted+=()=>removed.Set();
            using var drives=session.AttachBoth(pair,a,b,true);
            Require(drives.Ready && !session.Failed,"two idle mounts before bundle change");
            File.SetLastWriteTimeUtc(Path.Combine(path,"Info.plist"),DateTime.UtcNow.AddDays(-2));
            Require(removed.Wait(8000) && original.Faulted && session.Failed &&
                SpinWait.SpinUntil(()=>DriveLetters.Free(a) && DriveLetters.Free(b),5000),
                "idle change withdraws both Explorer drives");
        }
        Require(BundleMonitor.Active==baseline,"completed waits for changed mounts");
        Console.WriteLine($"PASS  idle membership and marker events, monitor close x64, idle dual withdrawal {mount}");
    }
    static void LargeBundle(string scratch)
    {
        const long high=12_000_000_000_000L;
        const int n=2051;
        string folder=MakeBundle(scratch,high);
        long last=high/512-1;
        AddMember(folder,@"bands\"+last.ToString("x"),new byte[]{0x7e,0xa7});
        byte[] marker=new byte[4];
        for(int i=0;i<n;i++)
        {
            int point=(919*i+17)%n;
            BitConverter.TryWriteBytes(marker,point+7);
            AddMember(folder,@"bands\"+point.ToString("x"),marker);
        }
        using var view=new SparseBundle(folder);
        Require(view.OpenBands==0 && view.Details.LogicalBands==high/512 &&
            view.Details.SuppliedBands==n+1 && view.Details.ZeroBytes==high-n*4-2,"multi-page sparse enumeration");
        int highest=0;
        for(int i=n-1;i>=0;i--)
        {
            view.Read(i*512,marker);
            Require(BitConverter.ToInt32(marker)==i+7,"multi-page exact member order");
            highest=Math.Max(highest,view.OpenBands);
        }
        Require(highest==64,"bounded handle retention");
        view.Read(last*512-1,marker);
        Require(marker.AsSpan().SequenceEqual(new byte[]{0,0x7e,0xa7,0}),"large offset member with a short tail");
        view.Read(high-4,marker);
        Require(BitConverter.ToInt32(marker)==0,"12 TB logical end");
        view.Read(2047*512,marker);
        Require(BitConverter.ToInt32(marker)==2054 && view.OpenBands==64,"reopen evicted file by identity");
        Console.WriteLine($"PASS  {high:N0} B logical, {n+1:N0} physical members, {highest} retained handles");
    }
}

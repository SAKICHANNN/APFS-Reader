using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Apfs.Mount;
using Apfs.Reader;
using Fsp;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Explicit opt-in only. No path argument, existing workspace, physical
    // device, drive letter, recursive cleanup or fallback to a different host.
    public static void DirectoryDriveTests()
    {
        string root=Environment.CurrentDirectory;
        if(!DriverLabLocation.Allowed(root,dedicated:true))
            throw new IOException("Select the offline NTFS test checkout.");
        string folder=root;
        foreach(string component in new[]{"artifacts","scratch"})
        {
            folder=Path.Combine(folder,component);
            const FileAttributes redirected=FileAttributes.ReparsePoint|FileAttributes.Offline|
                FileAttributes.Compressed|FileAttributes.Encrypted|(FileAttributes)0x440000;
            if((File.GetAttributes(folder)&(redirected|FileAttributes.Directory))!=FileAttributes.Directory)
                throw new IOException("Select an ordinary local scratch directory.");
        }
        string run=Path.Combine(folder,"directory-drive-"+Guid.NewGuid().ToString("N"));
        if(run.Length>192 || Path.Exists(run))throw new IOException("Unavailable test path.");
        MountRuntime.Prepare();
        Directory.CreateDirectory(run);
        if(File.GetAttributes(run).HasFlag(FileAttributes.ReparsePoint))throw new IOException("Unexpected redirection.");
        Console.WriteLine("DIRECTORY  "+Path.GetFileName(run));
        RunDirectoryDrives(run);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void RunDirectoryDrives(string folder)
    {
        var pair=LocalDrives.Create(Path.Combine(folder,"Example.apfswork"),"Example");
        string starter=pair.Starter.Path,workspace=pair.Workspace;
        string name=new string('画',234)+"📷.bin";
        var payload=new byte[1_048_583];
        new Random(1704).NextBytes(payload);
        byte[] marker=Guid.NewGuid().ToByteArray();
        uint edit=(uint)RandomNumberGenerator.GetInt32(1,int.MaxValue),view=edit+1;
        string digest;
        using(var source=Session.Image(starter))
        using(var pin=WorkspaceFileGuard.Open(workspace,false))
        {
            var selected=source.Inspect(source.Layout.Single());
            var catalog=source.Read(selected.Selection.Volumes.Single());
            source.CheckSpace();
            string identity=source.WorkspaceIdentity();
            using var log=new WorkspaceLog(pin.Stream,identity,false);
            var tree=new WorkspaceTree(catalog,log,pin.AvailableBytes);
            var opening=ImageWorkspaceOpen.Observe(log,pair.InitialWorkspaceSha256,default);
            LocalDrives.Bind(LocalDrives.Connection(workspace),source,tree,opening,default);
            tree.Write(tree.Create(@"\Marker.bin",false,0),0,marker);
            string? failure=null;
            var counters=new MountCounters();
            var fs=new WorkspaceFileSystem(tree,edit,counters,error=>failure=error,pending:true);
            Exercise("editing",fs,edit,false,fs.Activate,path=>
            {
                string album=Path.Combine(path,"Album");
                Directory.CreateDirectory(album);
                string first=Path.Combine(album,"incoming.tmp"),dest=Path.Combine(album,name);
                using(var file=new FileStream(first,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.WriteThrough))
                {
                    file.Write(payload);
                    file.Flush(true);
                }
                File.SetAttributes(first,FileAttributes.Hidden|FileAttributes.Archive);
                File.Move(first,dest);
                Require(!File.Exists(first) && File.GetAttributes(dest).HasFlag(FileAttributes.Hidden) &&
                    File.ReadAllBytes(dest).SequenceEqual(payload),"Windows create, flush, set Hidden, long rename and read");
                Require(Directory.EnumerateFiles(album).Single()==dest,"exact long entry in Windows enumeration");
                Console.WriteLine("WROTE  "+payload.Length+" bytes, component "+name.Length);
                Require(SpinWait.SpinUntil(()=>fs.Drain(),TimeSpan.FromSeconds(8)),
                    "no active requests at final workspace barrier");
            });
            Require(failure==null && !tree.Failed && !log.Faulted,"no session failure at detach");
            digest=WorkspaceReceipt.Capture(log,pin.Stream,identity,log.Fingerprint).Sha256;
            Require(log.Fingerprint==digest && digest!=opening,"all journal bytes match after Windows writes");
        }
        string Hash(string path)
        {
            using var file=File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(file));
        }
        Require(Hash(workspace)==digest && Hash(starter)==pair.Starter.Sha256,"sealed pair before preview");
        string copied=Path.Combine(folder,"Copied.bin");
        using(var preview=LocalDrives.OpenReadOnly(workspace,digest))
        {
            var selected=preview.Inspect(preview.Layout.Single());
            var catalog=preview.Read(selected.Selection.Volumes.Single());
            Require(preview.CheckSpace().Consistent && preview.LocalPreviewChecked &&
                catalog.Find("Album")!.Children.Single().Inode!.IsHidden,"replayed APFS hidden flag and allocation");
            var fs=new ReadOnlyFileSystem(catalog,view,new MountCounters(),MountRole.Single);
            Exercise("reading",fs,view,true,()=>{},path=>
            {
                string file=Path.Combine(path,"Album",name);
                File.Copy(file,copied,overwrite:false);
                Require(File.ReadAllBytes(copied).SequenceEqual(payload),"Windows copy from the APFS view");
                bool denied=false;
                try{using var handle=File.OpenHandle(file,FileMode.Open,FileAccess.Write,FileShare.Read);}
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException && (ex.HResult&65535) is 5 or 19)
                {
                    denied=true;
                    Console.WriteLine("DENIED  Win32 "+(ex.HResult&65535));
                }
                Require(denied && File.ReadAllBytes(file).SequenceEqual(payload),"write access denied with data intact");
            });
        }
        Require(Hash(workspace)==digest && Hash(starter)==pair.Starter.Sha256,"sealed pair unchanged after preview");
        Console.WriteLine("PASS  Windows directory mounts, APFS projection and byte-for-byte copy  "+Hash(copied));

        void Exercise(string mode,FileSystemBase fs,uint serial,bool readOnly,Action ready,Action<string> test)
        {
            string path=Path.Combine(folder,mode);
            Require(!Path.Exists(path),"new mount directory");
            try
            {
                using var host=new FileSystemHost(fs);
                int status=host.MountEx(path,4,null,false,0);
                if(status<0)throw new IOException($"WinFsp directory mount returned 0x{status:X8}.");
                ready();
                using(var handle=File.OpenHandle(Path.Combine(path,"Marker.bin"),FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    var label=new StringBuilder(128);
                    var type=new StringBuilder(128);
                    if(!DirectoryVolume(handle,label,label.Capacity,out var number,out uint length,out uint flags,type,type.Capacity))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    Console.WriteLine($"WINDOWS  {mode} {type} {label} component {length} flags 0x{flags:X}");
                    Require(number==serial && label.ToString().Contains("Example",StringComparison.Ordinal) &&
                        type.ToString()==(readOnly?"APFS-RO":"APFS-LOCAL") && length==(readOnly?255u:240u) &&
                        (flags&0xc0000u)==(readOnly?0x80000u:0u),"Windows confirmed the exact synthetic volume");
                    var actual=new byte[marker.Length];
                    Require(RandomAccess.Read(handle,actual,0)==marker.Length && actual.SequenceEqual(marker),"private test marker");
                }
                test(path);
            }
            finally
            {
                // WinFsp owns its temporary junction. Inspect the parent
                // without following the child and never remove it ourselves.
                bool gone=SpinWait.SpinUntil(()=>!Directory.EnumerateFileSystemEntries(folder).Contains(
                    path,StringComparer.OrdinalIgnoreCase),TimeSpan.FromSeconds(5));
                Console.WriteLine($"CLOSED  {mode} {gone}");
                Require(gone,"WinFsp released the temporary mount directory");
            }
        }
    }

    [DllImport("kernel32.dll",EntryPoint="GetVolumeInformationByHandleW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool DirectoryVolume(SafeFileHandle handle,StringBuilder label,int size,out uint serial,
        out uint component,out uint flags,StringBuilder name,int nameSize);
}

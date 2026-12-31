using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Fsp;
using Microsoft.Win32.SafeHandles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    // One opt-in synthetic filesystem, one temporary mount directory,
    // no drive letter, path arguments, device discovery or fallback.
    public static void ExistingWindows()
    {
        if(!DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true))
            throw new IOException("Select the offline NTFS test checkout.");
        using var scratch=new InputPath(Path.GetFullPath(Path.Combine("artifacts","scratch")));
        using var folder=new InputPath(ExistingScratch("existing-windows-"));
        Require(Path.GetDirectoryName(folder.Folder)==scratch.Folder &&
            !Directory.EnumerateFileSystemEntries(folder.Folder).Any(),"fresh test folder");
        using var location=new WorkspaceFileGuard.FolderLocation(folder.Folder,Guid.NewGuid());
        var seed=ExistingFixture(false);
        Console.WriteLine("WINDOWS  "+Path.GetFileName(folder.Folder));
        MountRuntime.Prepare();
        WindowsCopy.Run(folder.Folder,location,seed);
    }

    static class WindowsCopy
    {
        const string NewName="Windows edits.bin",Known="hardlink";
        [StructLayout(LayoutKind.Sequential)]
        struct UnicodeName { public ushort Length,Capacity;public nint Buffer; }
        [StructLayout(LayoutKind.Sequential)]
        struct Attributes
        {
            public uint Length;
            public nint Root,Name;
            public uint Flags;
            public nint Security,Quality;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Result {public nint Code,Information;}
        [DllImport("ntdll.dll",ExactSpelling=true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        static extern int NtCreateFile(out SafeFileHandle file,uint access,ref Attributes attrs,out Result status,
            nint allocation,uint flags,uint sharing,uint disposition,uint options,nint extended,uint length);

        // No absolute or caller-selected paths. Only the test's new leaf
        // can be created. An existing leaf is never opened with write access.
        static SafeFileHandle Relative(SafeFileHandle root,string name,bool create=false)
        {
            if(name is not (Known or NewName) || create && name!=NewName)throw new ArgumentException(nameof(name));
            var chars=GCHandle.Alloc(name,GCHandleType.Pinned);
            GCHandle entry=default;
            bool held=false;
            try
            {
                ushort size=checked((ushort)(name.Length*2));
                entry=GCHandle.Alloc(new UnicodeName{Length=size,Capacity=size,Buffer=chars.AddrOfPinnedObject()},
                    GCHandleType.Pinned);
                root.DangerousAddRef(ref held);
                var attrs=new Attributes{Length=(uint)Marshal.SizeOf<Attributes>(),Root=root.DangerousGetHandle(),
                    Name=entry.AddrOfPinnedObject(),Flags=0x1040}; // DONT_REPARSE | CASE_INSENSITIVE
                const uint open=1,createNew=2,synchronousFile=0x200060,sync=0x100000;
                uint access=sync|(create?0xC0000000u:0x80000000u);
                int result=NtCreateFile(out var file,access,ref attrs,out var status,
                    0,0x80,create?0u:7u,create?createNew:open,synchronousFile,0,0);
                if(result==0 && !file.IsInvalid && status.Information==(create?2:1))return file;
                file?.Dispose();
                throw new IOException($"Relative open of {name} failed with 0x{result:X8}.");
            }
            finally
            {
                if(held)root.DangerousRelease();
                if(entry.IsAllocated)entry.Free();
                chars.Free();
            }
        }

        static void Read(SafeFileHandle root,string name,byte[] expected)
        {
            using var file=Relative(root,name);
            var data=new byte[expected.Length];
            Require(RandomAccess.GetLength(file)==data.Length && RandomAccess.Read(file,data,0)==data.Length &&
                data.AsSpan().SequenceEqual(expected),"Windows readback of "+name);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Run(string folder,WorkspaceFileGuard.FolderLocation location,byte[] seed)
        {
            string source=Path.Combine(folder,"original.apfs"),output=Path.Combine(folder,"saved.apfs");
            WriteSeed(source,seed);
            var plan=NativeVolumes.PreviewCopy(source,output);
            // A request requires a syntactic letter. This value never reaches
            // a host, letter check, DOS path, device query or control channel.
            var request=plan.Request('Q');
            var data=ExistingBody(31,131089);
            string journalHash,copyHash;
            int xid;
            using(var session=Session.Image(source))
            {
                var (_,_,volume)=request.SelectVolume(session,default);
                var catalog=session.Read(volume);
                Require(session.CheckSpace().Consistent,"selected test image");
                var known=Contents(catalog,Known);
                Require(known.Length>0,"fixture control data");
                var (pin,log,tree,image)=NativeVolumes.PrepareExisting(request,session,default);
                using(pin)
                using(log)
                using(image)
                {
                    uint serial=(uint)RandomNumberGenerator.GetInt32(1,int.MaxValue);
                    var counters=new MountCounters();
                    string? failure=null;
                    var fs=new WorkspaceFileSystem(tree,serial,counters,s=>failure=s,pending:true,publish:image.Flush);
                    location.RequireVacant();
                    try
                    {
                        using var host=new FileSystemHost(fs);
                        int status=host.MountEx(location.MountPoint,4,null,false,0);
                        if(status<0)throw new IOException($"Directory host returned 0x{status:X8}.");
                        using var root=DriveMount.OpenWorkspaceFolder(location,serial,tree.Root.Info.Key,tree.ComponentLimit);
                        Reject<IOException>(()=>DriveMount.OpenWorkspaceFolder(location,serial+1,
                            tree.Root.Info.Key,tree.ComponentLimit).Dispose(),"foreign root serial");
                        Read(root,Known,known);
                        Require(!File.Exists(output) && image.State.Xid==4,"unchanged before activation");
                        Console.WriteLine("ROOT  checked APFS-LOCAL with matching fixture data");
                        fs.Activate();
                        using(var file=Relative(root,NewName,true))
                        {
                            RandomAccess.Write(file,data,0);
                            RandomAccess.FlushToDisk(file);
                            var before=image.State;
                            Require(before.Xid>4 && before.WholeDigest==null && !File.Exists(output),
                                "Windows flush commits the private image");
                            Require(!fs.Drain(),"do not release while a writer owns the file");
                            data[65535]^=1;
                            data[65536]^=1;
                            RandomAccess.Write(file,data.AsSpan(65535,2),65535);
                            RandomAccess.FlushToDisk(file);
                            Require(image.State.Xid>before.Xid && image.State.WholeDigest==null &&
                                !File.Exists(output),"second checkpoint on a two-byte patch");
                            Console.WriteLine($"FLUSH  {before.Xid} {image.State.Xid}");
                            data[^1]^=1;
                            RandomAccess.Write(file,data.AsSpan(data.Length-1),data.Length-1);
                        }
                        Read(root,NewName,data);
                        Require(SpinWait.SpinUntil(()=>fs.Drain(),TimeSpan.FromSeconds(10)),
                            "drain the last cached edit and close metadata");
                    }
                    catch(Exception error) when(failure!=null)
                    {
                        throw new IOException(failure,error);
                    }
                    finally
                    {
                        // WinFsp alone owns this temporary junction. Inspect its
                        // parent's directory entries, never remove it ourselves.
                        location.CheckParent();
                        bool gone=SpinWait.SpinUntil(()=>!Directory.EnumerateFileSystemEntries(folder)
                            .Contains(location.MountPoint,StringComparer.OrdinalIgnoreCase),TimeSpan.FromSeconds(5));
                        Console.WriteLine("CLOSED  "+gone);
                        Require(gone,"owned directory was released");
                    }
                    location.RequireVacant();
                    Require(failure==null && !tree.Failed && !catalog.Faulted && counters.Errors==0 &&
                        !File.Exists(output) && image.State.Generation==log.Generation &&
                        tree.PublicationDrained(log.Generation),"confirmation before publication");
                    journalHash=log.Fingerprint!;
                    copyHash=image.State.Sha256;
                    xid=image.State.Xid;
                    image.Commit();
                }
            }
            static string Digest(string path)=>Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            Require(File.ReadAllBytes(source).SequenceEqual(seed) && Digest(plan.Workspace)==journalHash &&
                Digest(output)==copyHash,"unchanged input and complete final digests");
            using(var reopened=Session.Image(output))
            {
                var selected=reopened.Inspect(reopened.Layout.Single());
                var read=reopened.Read(selected.Selection.Volumes.Single());
                Require(reopened.CheckSpace().Consistent && selected.Container.Uuid==plan.ContainerId &&
                    read.Volume.Uuid==plan.VolumeId && read.Volume.Xid==(ulong)xid &&
                    Contents(read,NewName).SequenceEqual(data),"all edits in the reopened APFS copy");
            }
            Console.WriteLine($"PASS  Windows copy {xid} {plan.SourceSha256} {journalHash} {copyHash}");
        }
    }
}

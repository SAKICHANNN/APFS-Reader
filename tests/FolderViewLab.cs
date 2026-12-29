using Apfs.Reader;
using System.Security.Cryptography;
using Location=Apfs.Reader.WorkspaceFileGuard.FolderLocation;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Opt in to exactly one temporary read-only folder. No device, image
    // path, letter or mount target can be supplied by the caller.
    public static void FolderViewLab()
    {
        string parent=Environment.CurrentDirectory;
        if(!DriverLabLocation.Allowed(parent,dedicated:true))
            throw new IOException("Select an offline NTFS test checkout.");
        const FileAttributes unsafeParent=FileAttributes.ReparsePoint|FileAttributes.Offline|
            FileAttributes.Encrypted|FileAttributes.Compressed|(FileAttributes)0x440000;
        foreach(string component in new[]{"artifacts","scratch"})
        {
            parent=Path.Combine(parent,component);
            if((File.GetAttributes(parent)&(unsafeParent|FileAttributes.Directory))!=FileAttributes.Directory)
                throw new IOException("Use a local scratch folder.");
        }
        string run=Path.Combine(parent,"folder-lab-"+Guid.NewGuid().ToString("N"));
        Guid id=Guid.NewGuid();
        string path=Location.Candidate(run,id);
        if(Path.Exists(run))throw new IOException("Unexpected test directory.");
        Directory.CreateDirectory(run);
        if((File.GetAttributes(run)&(unsafeParent|FileAttributes.Directory))!=FileAttributes.Directory)
            throw new IOException("Unexpected folder attributes.");
        Console.WriteLine("FOLDER  "+Path.GetFileName(run));

        byte[] data=new byte[1_048_583];
        new Random(2209).NextBytes(data);
        int Read(ulong file,long offset,Span<byte> dest)
        {
            if(file!=17)throw new IOException("Unexpected synthetic data stream.");
            data.AsSpan(checked((int)offset),dest.Length).CopyTo(dest);
            return dest.Length;
        }
        using var session=new Session(Fresh(4,[NewItem(16,2,"Album"),NewItem(17,16,"Travel 旅途.bin",data.Length)],Read),
            "Example","Memory");
        var view=session.Inspect(session.Layout.Single());
        var tree=session.Read(view.Selection.Volumes.Single());
        session.CheckSpace();
        Require(!tree.NeedsAttention && session.Device==null && session.Mount==null,"standalone test image");
        var file=tree.Root.Descendants().Single(e=>e.ObjectId==17);
        int signals=0;
        session.Unmounted+=()=>Interlocked.Increment(ref signals);
        try
        {
            var drive=session.AttachFolder(()=>new Location(run,id));
            Require(session.Mount==drive && drive.Ready && drive.UsesFolder && drive.DriveLetter==null &&
                drive.Root==path+@"\" && !drive.ResourceStreams,"verified Explorer folder, no letter");
            Reject<InvalidOperationException>(()=>session.AttachFolder(()=>throw new IOException("second host")),
                "second attachment is refused before reservation");
            Reject<InvalidOperationException>(()=>session.CheckSpace(),"no catalog changes while active");
            drive.Check();
            string full=Path.Combine(path,"Album","Travel 旅途.bin");
            Require(Directory.EnumerateDirectories(path).Single()==Path.GetDirectoryName(full) &&
                Directory.EnumerateFiles(Path.GetDirectoryName(full)!).Single()==full,"exact Windows listing");
            using(drive.Current.PinSelection(file.Parent!))
            using(drive.Current.PinSelection(file))
            using(var handle=drive.Current.OpenSelectedFile(file))
            using(var stream=new FileStream(handle,FileAccess.Read))
            {
                Require(SHA256.HashData(stream).SequenceEqual(SHA256.HashData(data)),"read via verified handle");
            }
            string copy=Path.Combine(run,"Copy.bin");
            File.Copy(full,copy,false);
            Require(File.ReadAllBytes(copy).SequenceEqual(data),"byte-for-byte Windows file copy");
            bool denied=false;
            try{using var access=File.OpenHandle(full,FileMode.Open,FileAccess.Write,FileShare.ReadWrite);}
            catch(Exception ex) when(ex is UnauthorizedAccessException or IOException && (ex.HResult&65535) is 5 or 19)
            {
                denied=true;
                Console.WriteLine("DENIED  Win32 "+(ex.HResult&65535));
            }
            Require(denied && File.ReadAllBytes(full).SequenceEqual(data) && drive.Counters.Errors==0,
                "Windows refused write access and the data is intact");
            drive.Check();
            Console.WriteLine("COPIED  "+data.Length+" bytes  "+Convert.ToHexString(SHA256.HashData(data)));
            session.Unmount();
            Require(!drive.Ready && !drive.IsMounted && session.Mount==null && signals==1 && !session.Failed,
                "one completed detach with the catalog still available");
            session.CheckSpace();
        }
        finally
        {
            session.Unmount();
            bool gone=SpinWait.SpinUntil(()=>!Directory.EnumerateFileSystemEntries(run).Contains(
                path,StringComparer.OrdinalIgnoreCase),TimeSpan.FromSeconds(5));
            Console.WriteLine("CLOSED  folder "+gone);
            Require(gone,"WinFsp removed its own mount point");
        }
        Console.WriteLine("PASS  read-only session, verified selection, copy and automatic folder release");
    }
}

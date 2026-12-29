using Apfs.Mount;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void FolderVolumeTests(string root)
    {
        // Matching synthetic NTFS mount point bytes. Only the parser
        // receives the test values. No reparse point is ever created.
        static byte[] Record(string target)
        {
            int size=Encoding.Unicode.GetByteCount(target);
            byte[] data=new byte[16+2*(size+2)];
            WriteUInt32LittleEndian(data,0xa0000003);
            WriteUInt16LittleEndian(data.AsSpan(4),(ushort)(data.Length-8));
            WriteUInt16LittleEndian(data.AsSpan(10),(ushort)size);
            WriteUInt16LittleEndian(data.AsSpan(12),(ushort)(size+2));
            WriteUInt16LittleEndian(data.AsSpan(14),(ushort)size);
            Encoding.Unicode.GetBytes(target,data.AsSpan(16));
            Encoding.Unicode.GetBytes(target,data.AsSpan(18+size));
            return data;
        }

        var id=Guid.NewGuid();
        string target=@"\Device\Volume"+id.ToString("B")+@"\";
        var correct=Record(target);
        Require(DriveMount.FolderTarget(correct)==id,"exact WinFsp NT volume name");
        for(int n=0;n<correct.Length;n++)
        {
            Reject<IOException>(()=>DriveMount.FolderTarget(correct.AsSpan(0,n)),"short mount record");
            var edit=correct.ToArray();
            edit[n]^=1;
            Reject<IOException>(()=>DriveMount.FolderTarget(edit),"changed mount record field or alias");
        }
        foreach(string bad in new[]{@"\Device\Volume"+Guid.Empty.ToString("B")+@"\",target[..^1],target+"more",
            target[..^1]+'x',target.Replace("Device","Server"),@"\??\D:\folder",@"\??\UNC\server\share",
            @"\Device\Volume{xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx}\"})
            Reject<IOException>(()=>DriveMount.FolderTarget(Record(bad)),"not an exact NT volume root");
        DriveLetters.RequireVolume(3,3,"APFS-RO",0x8000e,false);
        DriveLetters.RequireVolume(3,3,"APFS-RO",0xc000e,true);
        Reject<IOException>(()=>DriveLetters.RequireVolume(3,0,"APFS-RO",0x8000e,false),"missing mount serial");
        Reject<IOException>(()=>DriveLetters.RequireVolume(4,3,"APFS-RO",0x8000e,false),"different session");
        Reject<IOException>(()=>DriveLetters.RequireVolume(3,3,"NTFS",0x8000e,false),"different filesystem");
        Reject<IOException>(()=>DriveLetters.RequireVolume(3,3,"APFS-RO",14,false),"writable");
        Reject<IOException>(()=>DriveLetters.RequireVolume(3,3,"APFS-RO",0xc000e,false),"extra named streams");
        Reject<IOException>(()=>DriveLetters.RequireVolume(3,3,"APFS-RO",0x8000e,true),"missing named streams");

        using var image=Fresh(4,[],static (_,_,_)=>throw new InvalidOperationException());
        var catalog=InspectFresh(image);
        string parent=Directory.CreateDirectory(Path.Combine(root,"scratch","folder-check-"+id.ToString("N"))).FullName;
        Reject<IOException>(()=>DriveMount.InspectFolder(parent,2,catalog.Root,false),"ordinary NTFS directory");
        Reject<IOException>(()=>DriveMount.InspectFolder(Path.Combine(parent,"absent"),2,catalog.Root,false),"missing child");
        Require(!Directory.EnumerateFileSystemEntries(parent).Any(),"folder checks do not write");
        Console.WriteLine("PASS  exact WinFsp junction form, all cuts and changed bytes, serial, flags and missing roots");
    }
}

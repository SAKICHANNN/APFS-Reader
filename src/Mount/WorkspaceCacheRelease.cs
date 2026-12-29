using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Mount;

// The last mapped view can outlive Cleanup. Windows can also retain the
// cached file object after the view disappears. Re-opening and closing a
// read-only handle gives WinFsp a normal cleanup/purge opportunity. Never
// decrement any counter here: ONLY the driver's actual Close is evidence.
internal static class WorkspaceCacheRelease
{
    [StructLayout(LayoutKind.Sequential)]
    struct UnicodeName { public ushort Length,Capacity; public nint Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    struct Attributes
    {
        public uint Length;
        public nint Root,Name;
        public uint Flags;
        public nint Security,Quality;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Status { public nint Code,Result; }

    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string path,uint access,uint share,nint security,
        uint mode,uint options,nint template);
    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    static extern bool GetVolumeInformationByHandleW(SafeFileHandle file,nint name,uint size,
        out uint serial,out uint max,out uint flags,StringBuilder fs,uint capacity);
    [DllImport("ntdll.dll")]
    static extern int NtOpenFile(out SafeFileHandle file,uint access,
        ref Attributes attributes,out Status status,uint share,uint options);

    internal static void Probe(char letter,uint serial,IReadOnlyList<string> pending)
    {
        if(pending.Count==0)return;
        using var root=CreateFileW(DriveLetters.Normalize(letter)+@":\",0x1000a0,7,0,3,0x02200000,0);
        if(root.IsInvalid)return;
        var type=new StringBuilder(64);
        if(!GetVolumeInformationByHandleW(root,0,0,out var actual,out _,out var flags,type,64) ||
            actual!=serial || (flags&0xc0000u)!=0 || type.ToString()!="APFS-LOCAL")return;
        long start=Environment.TickCount64;
        foreach(string path in pending)
        {
            if(Environment.TickCount64-start>300)break;
            if(path.Length is <2 or >32760 || path[0]!='\\' ||
                path[1..].Split('\\').Any(part=>!WorkspaceManifest.ValidName(part)))continue;
            ProbeRelative(root,path[1..]);
        }
    }

    static void ProbeRelative(SafeFileHandle root,string name)
    {
        var chars=GCHandle.Alloc(name,GCHandleType.Pinned);
        GCHandle text=default;
        bool held=false;
        try
        {
            root.DangerousAddRef(ref held);
            ushort size=checked((ushort)(name.Length*2));
            text=GCHandle.Alloc(new UnicodeName{Length=size,Capacity=size,Buffer=chars.AddrOfPinnedObject()},
                GCHandleType.Pinned);
            var objectName=new Attributes
            {
                Length=(uint)Marshal.SizeOf<Attributes>(),Root=root.DangerousGetHandle(),
                Name=text.AddrOfPinnedObject(),Flags=0x1040 // DONT_REPARSE | CASE_INSENSITIVE
            };
            // OPEN only, never CREATE. No writes, metadata updates or data
            // reads. Don't wait on an application holding an exclusive oplock.
            _=NtOpenFile(out var file,0x100081,ref objectName,out _,7,0x200160);
            file?.Dispose();
        }
        finally
        {
            if(held)root.DangerousRelease();
            if(text.IsAllocated)text.Free();
            chars.Free();
        }
    }
}

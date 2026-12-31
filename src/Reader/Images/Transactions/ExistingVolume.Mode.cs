using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        // A Windows creator can finish writing after setting ReadOnly.
        // An attribute handle can also clear it. The dispatcher verifies
        // those grants and denies new writers, deletion and replacement.
        // Bind the exception to an exact prior journal row and disk mode.
        // Numeric-ID edits without this binding still require owner write.
        HashSet<ulong>? readOnlyFiles;

        static bool ReadOnly(WorkspaceContent info)=>(info.Attributes&WorkspaceTree.ReadOnly)!=0;

        void BindMode(Binding b)
        {
            if(!b.Folder && ReadOnly(b.Info) && (b.Info.Attributes&WorkspaceTree.Offline)==0)
                (readOnlyFiles??=[]).Add(b.File);
        }

        bool EditableMode(ulong id,ushort mode)=>(mode&0xe80)==0x80 ||
            mode==WorkspaceTree.ReadOnlyFileMode && readOnlyFiles?.Contains(id)==true;

        static void CopyMode(byte[] inode,WorkspaceContent next,Binding? before)
        {
            const ushort readOnly=WorkspaceTree.ReadOnlyFileMode,regular=0x81a4;
            ReadOnlySpan<byte> disk=inode;
            ushort mode=disk.U16(80);
            bool prior=before!=null && ReadOnly(before.Info);
            Need((mode==readOnly)==prior,"unbound file mode");
            if(ReadOnly(next)==prior)return;
            // Never discard execute, group-write, special or private
            // permission bits to force an unrelated mode into this pair.
            Need(mode is readOnly or regular,"cannot convert file permissions");
            W16(inode,80,prior?regular:readOnly);
        }
    }
}

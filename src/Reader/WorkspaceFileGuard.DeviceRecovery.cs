using Apfs.Core;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Reader;

internal sealed partial class WorkspaceFileGuard
{
    internal static WorkspaceFileGuard ExamineAwayFrom(string path,SourceExclusion source)=>
        new(path,false,inspect:true,exclude:source??throw new ArgumentNullException(nameof(source)));

    internal LocalStamp RecoveryStamp()
    {
        if(Stream.CanWrite || !Stream.CanRead)throw new IOException("恢复原件须保持独占只读。");
        VerifyPinnedDestination();
        OnlyDataStream(handle);
        return WindowsInput.Stamp(handle,false);
    }

    // Advisory only. The actual publisher opens a new set of pinned handles
    // and checks the mapping and unoccupied target again before creation.
    internal static void PreviewRecoveryAwayFrom(string path,long bytes,SourceExclusion source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var parts=CheckPath(path);
        var held=new List<SafeFileHandle>();
        SafeFileHandle? device=null;
        try
        {
            var (parent,volume)=PinParents(path,parts,held);
            var proof=PinDestination(source,parent,volume,held,out device);
            CheckVacantImage(parent,parts[^1],held,bytes);
            using var access=AtWriteBoundary(proof,()=>Relative(held[^1],"",Mode.Destination));
            if(WindowsInput.Stamp(access,true).Key!=WindowsInput.Stamp(held[^1],true).Key)
                throw new IOException("目标目录身份已变化。");
            proof.Verify();
        }
        finally
        {
            device?.Dispose();
            for(int i=held.Count-1;i>=0;i--)held[i].Dispose();
        }
    }
}

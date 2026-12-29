using System.Globalization;
using Apfs.Mount;

namespace Apfs.Reader;

public static partial class LocalDrives
{
    // Sample under the same dispatcher lock as the available bytes. The
    // current user-visible limit counts folders and files, excluding root.
    internal static DriveStatus Sample(DriveStatus status,MountCounters counters,WorkspaceLog log,
        WorkspaceTree tree)
    {
        if(!ReferenceEquals(log,tree.CommittedLog) || status.LocalDrive!=(tree.LocalItems!=null))
            throw new InvalidOperationException("The workspace and drive mode do not match.");
        return status.SampleWorkspace(counters,log,status.LocalDrive?Remaining(tree):tree.ReportedFreeBytes)
            with {LocalItemCount=tree.LocalItems,LocalCapacityBytes=status.LocalDrive?tree.AdmissionSpace?.CapacityBytes:null};
    }

    // Older managers reject unknown status fields. Keep the optional count
    // in the existing text slot of a state reply only. No path, name, token
    // or new field is sent. Never use this hint for writes or disconnection.
    const string OldPrefix="local-items-v1/",ItemsPrefix="local-items-v2/";

    internal static string? Inventory(DriveStatus status)=>
        status is {LocalDrive:true,LocalItemCount:int n,LocalCapacityBytes:CapacityBytes}?
            ItemsPrefix+n.ToString(CultureInfo.InvariantCulture):null;

    internal static DriveStatus ReadInventory(DriveStatus status,string? text)
    {
        if(!status.LocalDrive || text==null)return status with{LocalItemCount=null,LocalCapacityBytes=null};
        bool old=text.StartsWith(OldPrefix,StringComparison.Ordinal);
        string prefix=old?OldPrefix:ItemsPrefix;
        long capacity=old?EarlierCapacityBytes:CapacityBytes;
        if(!text.StartsWith(prefix,StringComparison.Ordinal) || text.Length>prefix.Length+5 ||
            !int.TryParse(text.AsSpan(prefix.Length),NumberStyles.None,CultureInfo.InvariantCulture,out int count) ||
            count<0 || count>MaxEntries || count!=0 && status.WorkspaceGeneration==0 ||
            text!=prefix+count.ToString(CultureInfo.InvariantCulture) || status.WorkspaceFreeBytes>capacity ||
            status.LocalCapacityBytes is long known && known!=capacity)
            throw new InvalidDataException("The local drive inventory is inconsistent.");
        return status with{LocalItemCount=count,LocalCapacityBytes=capacity};
    }
}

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
            with {LocalItemCount=tree.LocalItems};
    }

    // Older managers reject unknown status fields. Keep the optional count
    // in the existing text slot of a state reply only. No path, name, token
    // or new field is sent. Never use this hint for writes or disconnection.
    const string ItemsPrefix="local-items-v1/";

    internal static string? Inventory(DriveStatus status)=>
        status is {LocalDrive:true,LocalItemCount:int n}?ItemsPrefix+n.ToString(CultureInfo.InvariantCulture):null;

    internal static DriveStatus ReadInventory(DriveStatus status,string? text)
    {
        if(!status.LocalDrive || text==null)return status with{LocalItemCount=null};
        if(!text.StartsWith(ItemsPrefix,StringComparison.Ordinal) || text.Length>ItemsPrefix.Length+5 ||
            !int.TryParse(text.AsSpan(ItemsPrefix.Length),NumberStyles.None,CultureInfo.InvariantCulture,out int count) ||
            count<0 || count>MaxEntries || count!=0 && status.WorkspaceGeneration==0 ||
            text!=ItemsPrefix+count.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException("The local drive item count is unavailable.");
        return status with{LocalItemCount=count};
    }
}

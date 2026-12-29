using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Reader;

/// <summary>The first known obstacle to copying this selection into one empty folder.</summary>
public enum LocalCopyLimit { None,Items,Name,Duplicate,Capacity,Metadata }

/// <summary>
/// A size estimate for a new local drive. File names and paths are never retained.
/// The host figure is a lower bound for dense sequential copies. Further commits,
/// repeated writes, temporary files and filesystem overhead can increase it.
/// </summary>
public sealed record LocalCopyEstimate(int FileCount,LocalCopyLimit Limit,
    long FileBytes=0,long DriveBytes=0,long MinimumHostBytes=0)
{
    public bool FitsDrive=>Limit==LocalCopyLimit.None;
    public bool NeedsGrowingNames {get;internal init;}

    /// <summary>Smallest fixed image for this selection, if its names and allocation also fit there.</summary>
    public int? FixedImageMiB
    {
        get
        {
            if(!FitsDrive || NeedsGrowingNames || FileCount>NativeVolumes.MaxEntries)return null;
            foreach(int mib in NativeVolumes.SizesMiB)
                if(NativeVolumes.CapacityBytes(mib)>=DriveBytes)return mib;
            return null;
        }
    }

    /// <summary>A necessary space check only. Does not authorize creation or a copy.</summary>
    public bool HasRoom(LocalDriveSpace space)=>FitsDrive && space.CanCreate &&
        space.HostFreeBytes>=MinimumHostBytes && space.InitialFreeBytes>=DriveBytes;
}

public static partial class LocalDrives
{
    /// <summary>
    /// Check file names and lengths for a flat selection. No files are opened.
    /// A refused selection has no usable totals. The running drive checks each edit again.
    /// </summary>
    public static LocalCopyEstimate EstimateCopy(ReadOnlySpan<(string Name,long Bytes)> files)
    {
        int count=files.Length;
        if(count>MaxEntries)return new(count,LocalCopyLimit.Items);
        long fileBytes=0,driveBytes=0;
        long metadata=WorkspaceManifest.Envelope+WorkspaceManifest.ContentBytes; // updated root
        long journal=0;
        var names=new HashSet<string>(count,StringComparer.OrdinalIgnoreCase);
        var fixedNames=count<=NativeVolumes.MaxEntries?new HashSet<uint>(count):null;
        bool growingNames=false;
        foreach(var (name,length) in files)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(length);
            if(string.IsNullOrEmpty(name) || name.Length>WindowsNames.MaxPreservedLength)
                return new(count,LocalCopyLimit.Name);
            var entry=new WorkspaceName(WorkspaceTree.FirstNew,1,name,false,false);
            if(!entry.Portable)return new(count,LocalCopyLimit.Name);
            if(!names.Add(name))return new(count,LocalCopyLimit.Duplicate);
            if(fixedNames!=null && !growingNames && !BlankVolumeAdmission.AddFixedSpelling(name,fixedNames))
                growingNames=true;

            // Limit the input before converting to allocation units. Never
            // compute a rounded byte count from an unbounded file length.
            if(length>MaxFileBytes)return new(count,LocalCopyLimit.Capacity);
            long charge=(1+BlankVolumeAdmission.Pages(length))*BlankVolumeAdmission.Page;
            if(charge>CapacityBytes-driveBytes)return new(count,LocalCopyLimit.Capacity);
            driveBytes+=charge;
            fileBytes+=length;
            var (blocks,bytes)=WorkspaceTree.AllocationCost((ulong)length,wide:true);
            metadata+=WorkspaceManifest.NameBytes+entry.Utf8Length+WorkspaceManifest.FileSize(blocks);
            if(metadata>WorkspaceManifest.WideLimit)return new(count,LocalCopyLimit.Metadata);
            // At least one creation commit (body and seal) per new file.
            journal+=2L*Header+bytes;
        }
        long floor=starterBytes+Header+journal+WorkspaceTree.SnapshotReserve(wide:true)+Header;
        return new(count,LocalCopyLimit.None,fileBytes,driveBytes,Math.Max(MinimumFreeBytes,floor))
            {NeedsGrowingNames=growingNames};
    }
}

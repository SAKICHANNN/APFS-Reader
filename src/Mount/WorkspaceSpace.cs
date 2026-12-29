namespace Apfs.Mount;

internal sealed partial class WorkspaceTree
{
    // Windows asks how many more bytes of file data can fit. A journal
    // block has a 36-byte header and each 4 KiB record holds 4072 bytes.
    // Charge whole records and report whole Windows allocation units.
    // This is an estimate for sequential writes. Never use it to veto
    // overwrites, sparse extensions, truncation or cleanup.
    internal static long JournalPayload(long room)
    {
        const int unit=4096;
        long pages=Math.Max(0,room)/unit;
        long perBlock=WorkspaceData.LogPages(WorkspaceData.Page);
        long whole=pages/perBlock*WorkspaceData.Page;
        // A partial record group can contain one fewer full 4 KiB unit.
        long extra=Math.Max(0,pages%perBlock-1)*unit;
        return whole+extra;
    }

    internal long ReportedFreeBytes
    {
        get
        {
            long room=FreeBytes;
            // Native images have an independent admission budget and a
            // fresh aligned journal. Reported native space also takes the
            // minimum with the remaining image quota in both callers.
            // Standalone drives can contain enough long names that the
            // manifest fills before the logical quota or journal does.
            if(AdmissionSpace!=null && admission is not BlankVolumeAdmission{Standalone:true})
                return JournalPayload(room);
            long tail=StoredBytes%4096;
            if(tail!=0)room-=8192-tail;
            long metadata=WorkspaceManifest.Limit-ManifestBytes;
            // A CanDelete probe alone must not change the estimate.
            foreach(var node in deleteChecks)
                if(node.DeletePending && node.Linked && node.Parent!=null)
                    metadata-=WorkspaceManifest.NameBytes+WorkspaceManifest.ContentBytes;

            // Budget one long UTF-8 name, the file header and a parent
            // update. A second file is needed above the per-file cap.
            int entry=WorkspaceManifest.NameBytes+255*3+WorkspaceManifest.FileSize(0)+WorkspaceManifest.ContentBytes;
            long rows=Math.Max(0,metadata-entry)/WorkspaceManifest.BlockBytes;
            if(rows>WorkspaceData.MaxBlocks)
                rows=Math.Max(WorkspaceData.MaxBlocks,(metadata-2*entry)/WorkspaceManifest.BlockBytes);
            return Math.Min(JournalPayload(room),rows*WorkspaceData.Page);
        }
    }
}

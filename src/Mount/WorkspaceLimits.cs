using static Fsp.FileSystemBase;
namespace Apfs.Mount;

internal sealed partial class WorkspaceTree
{
    // Empty logs have no manifest yet. Subsequent deltas are measured against
    // the uncompressed, committed manifest, never the delta or physical log.
    int ManifestBytes=>log.MetadataSize switch
    {
        0 when log.Generation==0=>WorkspaceManifest.Envelope,
        >=WorkspaceManifest.Envelope and <=WorkspaceManifest.WideLimit and var size=>size,
        _=>throw Invalid()
    };

    internal bool CanStoreBasic(Node node)=>FitsContent(node,WorkspaceManifest.SizeOf(node.Info));

    // Never apply the projected volume limit to Room(): deletes, truncates
    // and in-place edits need journal space even when the volume is full.
    void CheckAttributes(uint attrs,bool folder)
    {
        uint allowed=Normal|Archive|(folder?Directory:0);
        if(admission is IExistingAdmission)allowed|=folder?Hidden:Hidden|ReadOnly;
        if(admission is BlankVolumeAdmission{Standalone:true})
            allowed|=(folder?Hidden:Hidden|ReadOnly)|WindowsFileHints.Allowed(folder);
        if(admission!=null && (attrs&~allowed)!=0)throw new WorkspaceRefused(STATUS_NOT_SUPPORTED);
    }

    readonly record struct AdmittedData(WorkspaceContent Info,long Length,long Remaining);
    AdmittedData? CheckLength(Node node,long length,long offset=0,int count=0)
    {
        if(admission==null)return null;
        var info=DataChange(node,WorkspaceTree.Now);
        var current=CurrentManifest();
        long remaining=admission is IExistingAdmission policy && count>0
            ?policy.CheckWrite(current,info,length,offset,count)
            :admission.CheckLength(current,info,length);
        return new(info,length,remaining);
    }

    bool FitsContent(Node node,int bytes)
    {
        ulong key=node.Info.Key; // canonical content key, even after unlinking an alias
        int previous=contents.TryGetValue(key,out var old)?WorkspaceManifest.SizeOf(old):0;
        return Fits(ManifestBytes+bytes-previous,names,contents,key,bytes);
    }

    // Creation and overwrite can specify a dense allocation before any
    // content is supplied. Test that request before publishing an empty
    // file. Ordinary EOF changes can still create holes beyond this limit.
    internal static (int Blocks,long Bytes) AllocationCost(ulong allocation,bool wide=false)
    {
        const int page=WorkspaceData.Page;
        if(allocation>(ulong)(wide?WorkspaceData.WideBlocks:WorkspaceData.MaxBlocks)*page)
            throw new WorkspaceRefused(STATUS_FILE_TOO_LARGE);
        int full=(int)(allocation/page),tail=(int)(allocation%page);
        long records=full*WorkspaceData.LogPages(page)+(tail==0?0:WorkspaceData.LogPages(tail));
        return (full+(tail==0?0:1),records*4096);
    }

    // Only the suffix beyond EOF must fit a dense append. Existing holes
    // and inherited source pages consume no additional rows. Rewriting the
    // last partial page costs a whole new record but can reuse its row.
    internal static (int Blocks,long Bytes) GrowthCost(WorkspaceData data,ulong allocation,bool wide=false)
    {
        const int page=WorkspaceData.Page;
        ulong length=(ulong)data.Length;
        if(allocation<length)throw new ArgumentOutOfRangeException(nameof(allocation));
        if(allocation==length)return (data.BlockCount,0);
        long first=data.Length/page;
        var (blocks,bytes)=AllocationCost(allocation-(ulong)first*page,wide);
        int replaced=length%page!=0 && data.PageIndex.ContainsKey(first)?1:0;
        return (data.BlockCount+blocks-replaced,bytes);
    }

    internal void CheckGrowth(Node node,ulong allocation)=>
        CheckDataCost(node,GrowthCost(node.Info.Data!,allocation,Wide));

    internal void CheckEmptyAllocation(Node node,ulong allocation)
    {
        if(allocation!=0)CheckDataCost(node,AllocationCost(allocation,Wide));
    }

    void CheckDataCost(Node node,(int Blocks,long Bytes) plan)
    {
        if(Failed || Catalog.Faulted)throw new WorkspaceRefused(STATUS_DEVICE_NOT_CONNECTED);
        if(plan.Blocks>FilePages)throw new WorkspaceRefused(STATUS_FILE_TOO_LARGE);
        if(!FitsContent(node,WorkspaceManifest.FileSize(plan.Blocks)))throw new WorkspaceRefused(STATUS_DISK_FULL);
        CheckJournalRoom(plan.Bytes);
    }

    void CheckJournalRoom(long bytes)
    {
        // FreeBytes already withholds enough for the maximum manifest and
        // seal. A partial tail needs an extra isolation page before resuming.
        long tail=log.FileBytes%4096;
        long gap=bytes!=0 && tail!=0?8192-tail:0;
        Room(bytes+gap);
    }

    // CanDelete precedes SetDelete or DELETE_ON_CLOSE under the dispatcher
    // lock. Remember only candidates, never mark anything pending here.
    // A cancelled probe consumes no quota. New entries need no reservation:
    // their removal drops a name and a body, and creation touched the parent.
    readonly HashSet<Node> deleteChecks=[];
    internal void CanDelete(Node node)
    {
        CheckRemovable(node);
        if(node.Key>=FirstNew)return;
        deleteChecks.RemoveWhere(n=>!n.DeletePending || !n.Linked);
        if(!deleteChecks.Add(node))return;
        if(Fits(ManifestBytes,names,contents,probe:node))return;
        deleteChecks.Remove(node);
        throw new WorkspaceRefused(STATUS_DISK_FULL);
    }

    bool Fits(long size,Dictionary<ulong,WorkspaceName> paths,Dictionary<ulong,WorkspaceContent> data,
        ulong replacing=0,int bytes=0,Node? probe=null)
    {
        const int tomb=WorkspaceManifest.NameBytes,parentTouch=WorkspaceManifest.ContentBytes;
        if(size>ManifestLimit)return false;
        if(size+(long)deleteChecks.Count*(tomb+parentTouch)<=ManifestLimit)return true;

        // A successful pending delete cannot report a late quota failure in
        // Cleanup. Account for any order of close and charge a parent once.
        // Never rely on a different link being the last one to close.
        var parents=new Dictionary<ulong,int>();
        foreach(var n in deleteChecks)
        {
            if(n!=probe && !n.DeletePending || n.Parent==null)continue;
            int delta=tomb;
            if(paths.TryGetValue(n.Key,out var path))
            {
                if(path.Deleted)continue; // this revision already accounted for the deletion
                delta-=WorkspaceManifest.SizeOf(path);
            }
            if(n.Body.Links==1)
            {
                if(n.Info.Key==replacing)delta-=bytes;
                else if(data.TryGetValue(n.Info.Key,out var content))delta-=WorkspaceManifest.SizeOf(content);
            }
            size+=Math.Max(0,delta);
            ulong parent=n.Parent.Info.Key;
            if(parent!=replacing && !data.ContainsKey(parent))
            {
                // A shrinking deletion can fund some or all of the first
                // parent record. Budget the most expensive possible first one.
                int needed=parentTouch+Math.Min(0,delta);
                int held=parents.GetValueOrDefault(parent);
                if(needed>held)
                {
                    size+=needed-held;
                    parents[parent]=needed;
                }
            }
            if(size>ManifestLimit)return false;
        }
        return true;
    }
}

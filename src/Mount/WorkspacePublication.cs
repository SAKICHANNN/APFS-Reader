using Vol=Fsp.Interop.VolumeInfo;
using Info=Fsp.Interop.FileInfo;

namespace Apfs.Mount;

internal sealed class WorkspacePublishingException():IOException("正在保存并复核 APFS 检查点。请在完成后刷新盘符。");

internal sealed partial class WorkspaceFileSystem
{
    // A native checkpoint can require several full scans. The writer still
    // owns gate for the whole operation. A fresh object per barrier keeps two
    // publications with identical quotas distinguishable. No tree traversal,
    // log fingerprint, generation or save receipt is exposed through it.
    sealed record Publication(long Capacity,long Remaining,Info Root,bool Closing);
    Publication? saving;
    internal bool Saving=>Volatile.Read(ref saving)!=null;

    void Publish(bool final)
    {
        publishing=true;
        try
        {
            if(tree.AdmissionSpace is {} quota)
                Volatile.Write(ref saving,new Publication(quota.CapacityBytes,quota.RemainingBytes,
                    Describe(tree.Root),final || tree.Root.DeletePending));
            publish!(final);
        }
        catch(Exception ex){throw new IOException("无法确认镜像检查点。"+ex.Message,ex);}
        finally
        {
            Volatile.Write(ref saving,null);
            publishing=false;
        }
    }

    // A null result gives the caller ownership of gate. A publisher calling
    // back on its own thread takes the normal locked path and fails Stopped.
    // Retry briefly so an observer already waiting for the journal flush can
    // notice the transition to a long native publication.
    Publication? Observe()
    {
        if(Monitor.TryEnter(gate))return null;
        do
        {
            if(Volatile.Read(ref saving) is {} view)return view;
        }while(!Monitor.TryEnter(gate,20));
        return null;
    }

    void EnterState(bool query)
    {
        if(!query)Monitor.Enter(gate);
        else if(Observe()!=null)throw new WorkspacePublishingException();
    }

    // GetDiskFreeSpaceEx and GetVolumeInformation may first open the root
    // directory. Only untracked, non-mutating handles to that exact directory
    // can use the frozen description. Directory enumeration and all other
    // opens continue under the dispatcher lock.
    const uint RootReadMask=0x801200A9; // generic read, synchronize, read control, attributes, traverse, EA, list
    static bool RootRead(string path,uint options,uint access)=>path==@"\" &&
        (access&~RootReadMask)==0 && (options&(NonDirectory|DeleteOnClose))==0 && (options>>24) is 0 or 1;
    bool RootRead(object node,object desc)=>ReferenceEquals(node,tree.Root) &&
        desc is Handle {Counted:0,ClosingWrite:false} h && ReferenceEquals(node,h.Item) && (h.Access&~RootReadMask)==0;

    readonly ref struct RootLease(object gate,Publication? view)
    {
        internal Publication? View {get;}=view;
        public void Dispose(){if(View==null)Monitor.Exit(gate);}
    }
    RootLease EnterRoot(bool eligible,bool verify=true)
    {
        if(!eligible)
        {
            Monitor.Enter(gate);
            return new(gate,null);
        }
        while(Observe() is {} view)
        {
            // Match Ready's periodic source check for callbacks that use it.
            if(verify && !view.Closing && !Lost)tree.Catalog.Verify(false);
            if(ReferenceEquals(view,Volatile.Read(ref saving)))return new(gate,view);
        }
        return new(gate,null);
    }

    bool Lost=>tree.Catalog.Faulted || tree.CommittedLog.FailureObserved;
    public override int GetVolumeInfo(out Vol info)
    {
        info=default;
        while(Observe() is {} view)
        {
            if(view.Closing || Lost)return STATUS_DEVICE_NOT_CONNECTED;
            // Only the quota is frozen. Other applications can consume
            // backing space while this stage is being written. Read the
            // live allowance from the original, still pinned volume handle.
            long room=WorkspaceTree.JournalPayload(tree.FreeBytes);
            Vol current=default;
            current.TotalSize=(ulong)view.Capacity;
            current.FreeSize=(ulong)Math.Min(room,view.Remaining);
            current.SetVolumeLabel(label);
            if(Lost)return STATUS_DEVICE_NOT_CONNECTED;
            if(!ReferenceEquals(view,Volatile.Read(ref saving)))continue;
            info=current;
            return STATUS_SUCCESS;
        }
        try
        {
            if(Stopped)return STATUS_DEVICE_NOT_CONNECTED;
            long free=tree.ReportedFreeBytes;
            if(tree.AdmissionSpace is {} quota)
            {
                info.TotalSize=(ulong)quota.CapacityBytes;
                info.FreeSize=(ulong)Math.Min(free,quota.RemainingBytes);
            }
            else
            {
                info.TotalSize=checked((ulong)free+(ulong)tree.StoredBytes);
                info.FreeSize=(ulong)free;
            }
            info.SetVolumeLabel(label);
            if(Stopped){info=default;return STATUS_DEVICE_NOT_CONNECTED;}
            return STATUS_SUCCESS;
        }
        finally{Monitor.Exit(gate);}
    }
}

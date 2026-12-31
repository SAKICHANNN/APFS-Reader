using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Fsp;
using Info=Fsp.Interop.FileInfo;
using Node=Apfs.Mount.WorkspaceTree.Node;
namespace Apfs.Mount;

// A separate filesystem type, never a switch that turns off the protections
// of ReadOnlyFileSystem. Only the workspace log and optional newly created
// volume stage can be written. Neither of them is the source.
internal sealed partial class WorkspaceFileSystem:FileSystemBase
{
    readonly object gate=new();
    readonly HashSet<Handle> awaitingClose=[];
    readonly uint serial;
    readonly string label;
    readonly WorkspaceTree tree;
    readonly MountCounters counters;
    readonly byte[] directoryAcl,fileAcl;
    readonly Action<string> stop;
    // Optional synchronous consumer of an already flushed workspace. It runs
    // under the dispatcher lock. It must use independent handles and must not
    // open this mount, perform host control or dispatch work back to this FS.
    readonly Action<bool>? publish;
    bool failed,active,publishing;
    const uint Execute=0x20,DeleteOnClose=0x1000,OpenDirectory=1,NonDirectory=64;
    const uint Mutating=0x500D0156,WriteData=0x40000006,ReadData=0x80000001;
    const long MaxFile=long.MaxValue-4095;
    sealed class Handle(Node node,uint access,bool count)
    {
        internal readonly Node Item=node;
        internal readonly uint Access=access;
        internal readonly bool ClosingWrite=(access&WriteData)!=0 && !node.Folder;
        internal int Counted=count?1:0;
    }
    internal void Activate()
    {
        lock(gate)
        {
            if(Stopped)throw new IOException("工作区已失效，不能启用写入。");
            active=true;
        }
    }
    static bool Granted(object node,object desc,uint mask)=>desc is Handle h &&
        ReferenceEquals(node,h.Item) && (h.Access&mask)!=0;
    static bool CanWrite(object node,object desc)=>Granted(node,desc,WriteData);
    internal WorkspaceFileSystem(WorkspaceTree tree,uint serial,MountCounters counters,Action<string> stop,bool pending=false,
        Action<bool>? publish=null)
    {
        tree.CheckWriteProfile();
        active=!pending;
        this.publish=publish;
        // A fitted local workspace has a quota but publishes only on export.
        label=MountLabel.Editable(tree.Catalog.Volume.Name,publish!=null && tree.AdmissionSpace!=null,
            MountRuntime.EnglishLabels);
        this.tree=tree;this.serial=serial;this.counters=counters;this.stop=stop;
        using var identity=WindowsIdentity.GetCurrent();
        string sid=identity.User?.Value??throw new UnauthorizedAccessException("无法确认当前用户。");
        // Directories permit traversal. Files never grant execution or ACL changes.
        directoryAcl=Acl(sid,"0x001301ff");
        fileAcl=Acl(sid,"0x0013019f");
    }
    static byte[] Acl(string sid,string rights)
    {
        var sd=new RawSecurityDescriptor($"O:{sid}G:{sid}D:P(A;;{rights};;;{sid})");
        byte[] bytes=new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes,0);
        return bytes;
    }
    public override int Init(object state)
    {
        var host=(FileSystemHost)state;
        host.SectorSize=512;host.SectorsPerAllocationUnit=8;
        host.MaxComponentLength=tree.ComponentLimit;
        host.FileSystemName="APFS-LOCAL";host.VolumeSerialNumber=serial;
        host.VolumeCreationTime=tree.Root.Info.Creation;
        host.FileInfoTimeout=0;host.DirInfoTimeout=0;host.VolumeInfoTimeout=tree.AdmissionSpace==null?500u:0u;host.SecurityTimeout=0;
        host.CasePreservedNames=true;host.UnicodeOnDisk=true;
        host.PersistentAcls=true;host.NamedStreams=false;
        host.FlushAndPurgeOnCleanup=true;
        host.PostCleanupWhenModifiedOnly=false;
        host.PostDispositionWhenNecessaryOnly=false;
        host.RejectIrpPriorToTransact0=true;
        return STATUS_SUCCESS;
    }
    public override void DispatcherStopped(bool normally){if(!normally)counters.Interrupted();}
    public override void Unmounted(object state)=>counters.Unmounted();
    public override int ExceptionHandler(Exception ex)=>ReportFailure(ex,false);
    int ReportFailure(Exception ex,bool deferred)
    {
        // A synchronous quota rejection can be retried. Data from a failed
        // paging write may already have been accepted by Windows applications.
        if(!deferred && !tree.Failed)
        {
            if(ex is WorkspaceRefused refusal)return refusal.Status;
            if(ex is ArgumentOutOfRangeException or OverflowException)return STATUS_INVALID_PARAMETER;
        }
        lock(gate)
        {
            if(!failed)
            {
                failed=true;
                string reason=deferred?"Windows 缓存数据未能写入，无法确认已保存。":"本地工作区读写异常。";
                stop(reason+"已停止挂载。请保留原镜像和工作区，重新打开后核对。"+ex.Message);
            }
        }
        return ex is WorkspaceRefused late?late.Status:STATUS_IO_DEVICE_ERROR;
    }
    internal void ReadState(Action inspect,bool query=false)
    {
        EnterState(query);
        try
        {
            if(Ready()!=STATUS_SUCCESS)throw new IOException("盘符状态无法核实。");
            inspect();
            if(Stopped)throw new IOException("取样期间来源或工作区已断开。");
        }
        finally{Monitor.Exit(gate);}
    }

    internal bool Drain(CancellationToken cancel=default)=>DrainRevision(cancel,null);

    internal bool DrainRevision(CancellationToken cancel,long? generation)
    {
        lock(gate)
        {
            // A wait for callbacks can outlive the manager's release offer.
            // After counters.TryDrain succeeds, always finish the barrier.
            cancel.ThrowIfCancellationRequested();
            // Compare under the same gate as the last write and admission
            // shutdown. A stale export plan cannot close a newer revision.
            if(Stopped || generation.HasValue && generation.Value!=tree.Generation || !counters.TryDrain())return false;
            // No further handles or callbacks can change the tree. Include
            // late cleanup metadata and deletions before issuing any receipt.
            if(active && Barrier(final:true)!=STATUS_SUCCESS)throw new IOException("无法确认卸载时的最终保存。");
            failed=true; // No callbacks starting after the barrier may change metadata.
            if(active && publish!=null)tree.ConfirmPublicationDrain();
            return true;
        }
    }
    // Recheck after copying output, sampling the backing volume or committing
    // a change. Completion checks never start another source verification.
    bool Stopped=>failed || publishing || tree.Failed || tree.Catalog.Faulted;
    int Completion()=>Stopped?STATUS_DEVICE_NOT_CONNECTED:STATUS_SUCCESS;
    int Ready()
    {
        if(Stopped)return STATUS_DEVICE_NOT_CONNECTED;
        tree.Catalog.Verify(false);
        return Completion();
    }
    static ulong Align(ulong n)=>(n+4095)&~4095UL;
    static ulong Allocation(Node node)=>Math.Max(Align((ulong)node.Length),node.Body.AllocationHint);
    static Info Describe(Node node)
    {
        var item=node.Info;
        ulong size=(ulong)node.Length;
        return new Info
        {
            FileAttributes=item.Attributes,FileSize=size,AllocationSize=Allocation(node),
            CreationTime=item.Creation,LastWriteTime=item.Write,ChangeTime=item.Change,LastAccessTime=item.Access,
            IndexNumber=item.Key,HardLinks=0
        };
    }

    public override int GetSecurityByName(string path,out uint attrs,ref byte[] sd)
    {
        using(var scope=EnterRoot(path==@"\",verify:false))
        {
            attrs=0;
            if(scope.View is {} view)
            {
                if(view.Closing || Lost)return STATUS_DEVICE_NOT_CONNECTED;
                attrs=view.Root.FileAttributes;
                if(sd!=null)sd=directoryAcl;
                return STATUS_SUCCESS;
            }
            if(Stopped)return STATUS_DEVICE_NOT_CONNECTED;
            var node=tree.Find(path);
            if(node==null)return STATUS_OBJECT_NAME_NOT_FOUND;
            attrs=node.Info.Attributes;
            if(sd!=null)sd=node.Folder?directoryAcl:fileAcl;
            return Completion();
        }
    }
    public override int GetSecurity(object node,object desc,ref byte[] sd)
    {
        using(var scope=EnterRoot(RootRead(node,desc)))
        {
            if(scope.View is {} view)
            {
                if(view.Closing || Lost)return STATUS_DEVICE_NOT_CONNECTED;
                if(sd!=null)sd=directoryAcl;
                return STATUS_SUCCESS;
            }
            if(sd!=null)sd=((Node)node).Folder?directoryAcl:fileAcl;
            return Ready();
        }
    }
    public override int SetSecurity(object node,object desc,AccessControlSections sections,byte[] sd)=>STATUS_ACCESS_DENIED;

    int Opened(Node n,uint access,bool create,out object node,out object desc,out Info info,out string normal)
    {
        node=desc=null!;normal=null!;info=default;
        bool track=create || (!n.Folder && (access&ReadData)!=0) || (access&Mutating)!=0;
        var h=new Handle(n,access,track);
        if(track && !counters.TryOpen())return STATUS_DEVICE_NOT_CONNECTED;
        node=n;desc=h;info=Describe(n);normal=n.Path;
        if(Stopped)
        {
            Release(h);
            node=desc=null!;normal=null!;info=default;
            return STATUS_DEVICE_NOT_CONNECTED;
        }
        return STATUS_SUCCESS;
    }
    public override int Open(string path,uint options,uint access,out object node,out object desc,
        out Info info,out string normal)
    {
        using(var scope=EnterRoot(RootRead(path,options,access)))
        {
            node=desc=null!;normal=null!;info=default;
            if(scope.View is {} view)
            {
                if(view.Closing || Lost)return STATUS_DEVICE_NOT_CONNECTED;
                node=tree.Root;desc=new Handle(tree.Root,access,false);info=view.Root;normal=path;
                return STATUS_SUCCESS;
            }
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            var n=tree.Find(path);
            if(n==null)return STATUS_OBJECT_NAME_NOT_FOUND;
            if(n.DeletePending)return STATUS_DELETE_PENDING;
            if(n.Folder && (options&NonDirectory)!=0)return STATUS_FILE_IS_A_DIRECTORY;
            if(!n.Folder && (options&OpenDirectory)!=0)return STATUS_NOT_A_DIRECTORY;
            if(!n.Folder && (access&Execute)!=0)return STATUS_ACCESS_DENIED;
            if(!n.Body.Available && (access&(ReadData|Mutating))!=0)
            {
                counters.DenyData(MountDataDenial.FileOpen);
                return STATUS_FILE_CORRUPT_ERROR;
            }
            if(!active && ((access&Mutating)!=0 || (options&DeleteOnClose)!=0))return STATUS_DEVICE_NOT_READY;
            if(!n.CanEdit && ((access&WriteData)!=0 || (options&DeleteOnClose)!=0))return STATUS_ACCESS_DENIED;
            if(!n.Folder && (access&WriteData)!=0)
            {
                try{tree.CheckWriteHandle(n);}
                catch(Exception ex){return ExceptionHandler(ex);}
            }
            if((options&DeleteOnClose)!=0)
            {
                try{tree.CanDelete(n);}
                catch(WorkspaceRefused refusal){return refusal.Status;}
                if(tree.FreeBytes==0)return STATUS_DISK_FULL;
            }
            // A writable handle can generate timestamp and archive updates in
            // Cleanup, which has no error return. Refuse a known quota failure
            // before granting that handle. Deletion has its own budget above.
            else if(!n.Folder && (access&WriteData)!=0 && !tree.CanStoreBasic(n))
                return STATUS_DISK_FULL;
            int status=Opened(n,access,false,out node,out desc,out info,out normal);
            if(status==STATUS_SUCCESS && (options&DeleteOnClose)!=0)n.DeletePending=true;
            return status;
        }
    }
    public override int Create(string path,uint options,uint access,uint attrs,byte[] sd,ulong allocation,
        out object node,out object desc,out Info info,out string normal)
    {
        lock(gate)
        {
            node=desc=null!;normal=null!;info=default;
            if(Ready()!=STATUS_SUCCESS)return STATUS_DEVICE_NOT_CONNECTED;
            if(!active)return STATUS_DEVICE_NOT_READY;
            bool folder=(options&OpenDirectory)!=0;
            if(!folder && (access&Execute)!=0)return STATUS_ACCESS_DENIED;
            if((attrs&0x400U)!=0)return STATUS_NOT_SUPPORTED;
            if((options&DeleteOnClose)!=0 && (attrs&WorkspaceTree.ReadOnly)!=0)return STATUS_CANNOT_DELETE;
            if(allocation>MaxFile || allocation>(ulong)tree.FreeBytes ||
                tree.AdmissionSpace is {} quota && Align(allocation)+4096>(ulong)quota.RemainingBytes)
                return STATUS_DISK_FULL;
            try
            {
                var n=tree.Create(path,folder,attrs,Align(allocation));
                int result=Opened(n,access,true,out node,out desc,out info,out normal);
                if(result==STATUS_SUCCESS && (options&DeleteOnClose)!=0)n.DeletePending=true;
                if(result==STATUS_SUCCESS && !folder)info.AllocationSize=n.Body.AllocationHint=Align(allocation);
                return result;
            }
            catch(Exception ex){return ExceptionHandler(ex);}
        }
    }
    public override int GetFileInfo(object node,object desc,out Info info)
    {
        using(var scope=EnterRoot(RootRead(node,desc)))
        {
            if(scope.View is {} view)
            {
                info=default;
                if(view.Closing || Lost)return STATUS_DEVICE_NOT_CONNECTED;
                info=view.Root;
                return STATUS_SUCCESS;
            }
            info=Describe((Node)node);
            return Ready();
        }
    }
    int Barrier(bool final)
    {
        try
        {
            int status=Ready();
            if(status!=STATUS_SUCCESS)return status;
            tree.CommittedLog.FlushCommitted();
            if(Stopped)return STATUS_DEVICE_NOT_CONNECTED;
            if(publish!=null && active)Publish(final);
            return Ready();
        }
        catch(Exception ex){return ExceptionHandler(ex);}
    }
    public override int Flush(object node,object desc,out Info info)
    {
        lock(gate)
        {
            info=node is Node n?Describe(n):default;
            return Barrier(final:false);
        }
    }

    void Release(object desc)
    {
        if(desc is Handle h && Interlocked.Exchange(ref h.Counted,0)!=0)counters.Cleanup();
    }
    public override void Close(object node,object desc)
    {
        if(RootRead(node,desc))return;
        lock(gate)
        {
            if(desc is Handle h)awaitingClose.Remove(h);
            Release(desc);
        }
    }

    internal string[] PendingWriteClosures(bool query=false)
    {
        EnterState(query);
        try
        {
            if(!active || failed || tree.Failed || awaitingClose.Count==0)return [];
            return awaitingClose.Where(h=>h.Counted!=0 && h.Item.Linked && !h.Item.DeletePending)
                .Select(h=>h.Item.Path).Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToArray();
        }
        finally{Monitor.Exit(gate);}
    }
    public override void Cleanup(object node,object desc,string name,uint flags)
    {
        if((flags&(CleanupDelete|CleanupSetArchiveBit|CleanupSetLastWriteTime|CleanupSetChangeTime))==0 &&
            RootRead(node,desc))return;
        lock(gate)
        {
            try
            {
                var n=(Node)node;
                if(!n.Linked || !active || failed || tree.Failed)return;
                if((flags&CleanupSetAllocationSize)!=0)n.Body.AllocationHint=0;
                if((flags&CleanupDelete)!=0)
                {
                    // The last cleanup may belong to a read-only handle after
                    // another handle successfully marked the file for deletion.
                    tree.Delete(n);
                }
                else
                {
                    // This may be a non-final cleanup. Only SetDelete(false)
                    // cancels a delete already requested on another handle.
                    // Access-time-only cache probes never dirty a local workspace.
                    uint attrs=(flags&CleanupSetArchiveBit)!=0?n.Info.Attributes|WorkspaceTree.Archive:uint.MaxValue;
                    if(attrs!=uint.MaxValue || (flags&(CleanupSetLastWriteTime|CleanupSetChangeTime))!=0)
                    {
                        ulong now=WorkspaceTree.Now;
                        tree.Basic(n,attrs,0,0,(flags&CleanupSetLastWriteTime)!=0?now:0,
                            (flags&CleanupSetChangeTime)!=0?now:0,automatic:true);
                    }
                }
            }
            catch(Exception ex)
            {
                // Windows cannot report a Cleanup error to the application.
                // Refuse to keep serving a possibly misleading namespace.
                failed=true;
                stop("本地改动无法确认文件关闭结果，已停止挂载。"+ex.Message);
            }
            finally
            {
                if(desc is Handle{ClosingWrite:true,Counted:1} h)awaitingClose.Add(h);
                else Release(desc);
            }
        }
    }
}

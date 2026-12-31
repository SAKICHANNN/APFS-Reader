using static Fsp.FileSystemBase;
namespace Apfs.Mount;

internal sealed partial class WorkspaceTree
{
    // A successful mutation has a fully flushed local commit. Nodes are only
    // updated after that point. Any uncertain flush makes this instance terminal.
    sealed class Revision(WorkspaceTree tree)
    {
        readonly DraftRows<WorkspaceName> paths=new(tree.names,tree.localSnapshot?.Names,static row=>row.Key);
        readonly DraftRows<WorkspaceContent> data=new(tree.contents,tree.localSnapshot?.Contents,static row=>row.Key);
        readonly Dictionary<Body,WorkspaceContent> update=[];
        long size=tree.ManifestBytes;
        internal ulong Next=tree.next;
        void Path(ulong key,WorkspaceName? value)
        {
            if(paths.Set(key,value) is {} old)size-=WorkspaceManifest.SizeOf(old);
            if(value!=null)size+=WorkspaceManifest.SizeOf(value);
        }
        internal void Put(Node node,WorkspaceContent value)
        {
            update[node.Body]=value;
            if(node.Body.Links==0 && node.Key<FirstNew)return;
            if(data.Set(value.Key,value) is {} old)size-=WorkspaceManifest.SizeOf(old);
            size+=WorkspaceManifest.SizeOf(value);
        }
        internal void Touch(Node parent,ulong now)=>Put(parent,parent.Info with{Write=now,Change=now});
        internal void Move(Node node,Node parent,string name)=>
            Path(node.Key,new(node.Key,parent.Key,name,node.Folder,false));
        internal void Remove(Node node)
        {
            Path(node.Key,node.Key<FirstNew?new(node.Key,0,"",node.Folder,true):null);
            if(node.Body.Links==1 && data.Set(node.Info.Key,null) is {} old)
                size-=WorkspaceManifest.SizeOf(old);
        }
        bool Fits(long proposed)
        {
            // Only inherited names can reserve space for a future tombstone.
            if(tree.localSnapshot!=null && tree.deleteChecks.Count!=0)throw Invalid();
            return tree.Fits(proposed,paths.ForLimits,data.ForLimits);
        }
        internal void CheckNewFile(ulong allocation)
        {
            if(allocation==0)return;
            var plan=AllocationCost(allocation,tree.Wide);
            // The draft already includes this file's empty data header, its
            // directory entry and the parent update. Charge just the rows.
            if(!Fits(size+(long)plan.Blocks*WorkspaceManifest.BlockBytes))
                throw WorkspaceRefused.Full();
            tree.CheckJournalRoom(plan.Bytes);
        }
        internal void Publish(long? admitted=null)
        {
            tree.Room(0);
            if(!Fits(size))throw new WorkspaceRefused(STATUS_DISK_FULL);
            var plan=new WorkspaceManifest(Next,paths.Prepare(),data.Prepare());
            tree.CommitRevision(plan,size,admitted);
            tree.names=paths.Accept();
            tree.contents=data.Accept();
            tree.next=Next;
            foreach(var (record,info) in update)record.Item=info;
        }
    }

    // Only a standalone local drive can retain a private manifest here.
    // Its sealed admission policy reads the candidate without exposing it.
    // General workspaces and other policies still get independent arrays.
    WorkspaceManifest? localSnapshot;

    // Replacing one existing file does not add names or keys. Copy just
    // the array of content references, preserving the original rows until
    // both journal flushes succeed. The full encoder still checks key
    // pairing, ranges, sizes and digests for the complete candidate.
    void ReplaceLocalFile(WorkspaceManifest prior,Node node,WorkspaceContent value,long admitted)
    {
        var old=node.Info;
        if(old.Data==null || value.Data==null || value.Key!=node.Key || old.Key!=node.Key ||
            !contents.TryGetValue(node.Key,out var current) || !ReferenceEquals(old,current) ||
            prior.NextKey!=next || prior.Names.Length!=names.Count || prior.Contents.Length!=contents.Count)
            throw Invalid();
        Room(0);
        int bytes=WorkspaceManifest.SizeOf(value);
        if(!FitsContent(node,bytes))throw WorkspaceRefused.Full();
        long length=ManifestBytes+bytes-WorkspaceManifest.SizeOf(old);
        int slot=LowerBound(prior.Contents,node.Key,static row=>row.Key);
        if(slot==prior.Contents.Length || !ReferenceEquals(old,prior.Contents[slot]))throw Invalid();
        var rows=(WorkspaceContent[])prior.Contents.Clone();
        rows[slot]=value;
        CommitRevision(prior with{Contents=rows},length,admitted);
        contents[node.Key]=value;
        node.Body.Item=value;
    }

    void CommitRevision(WorkspaceManifest plan,long size,long? admitted)
    {
        // Data writes already checked the exact new size and metadata
        // before append. Never call a veto-capable policy a second time.
        var space=AdmissionSpace;
        if(admission!=null)
            space=(space!.Value.CapacityBytes,admitted??admission.Check(plan));
        var pending=new WorkspaceLog.Pending(log,plan,size,localSnapshot!=null);
        if(Failed || Catalog.Faulted)throw WorkspaceRefused.Disconnected();
        try
        {
            pending.Publish(Catalog);
            if(Catalog.Faulted)throw WorkspaceRefused.Disconnected();
        }
        catch{Failed=true;throw;}
        if(localSnapshot!=null)localSnapshot=plan;
        AdmissionSpace=space;
    }

    void Room(long bytes)
    {
        if(Failed || Catalog.Faulted)throw new WorkspaceRefused(STATUS_DEVICE_NOT_CONNECTED);
        Catalog.Verify(false);
        long free=bytes==0?CommitRoom:FreeBytes;
        if(Failed || Catalog.Faulted)throw new WorkspaceRefused(STATUS_DEVICE_NOT_CONNECTED);
        if(bytes>free || free==0)throw new WorkspaceRefused(STATUS_DISK_FULL);
    }

    internal Node Create(string path,bool folder,uint attrs,ulong allocation=0)
    {
        var (parent,name)=Destination(path);
        if(parent.Child(name)!=null)throw new WorkspaceRefused(STATUS_OBJECT_NAME_COLLISION);
        if(next==ulong.MaxValue)throw new WorkspaceRefused(STATUS_DISK_FULL);
        CheckDestination(null,parent,name);
        CheckAttributes(attrs,folder);
        var now=Now;
        var item=new WorkspaceContent(next,Attributes(attrs,folder),now,now,now,now,
            folder?null:WorkspaceData.Original(0));
        var child=new Node(next,name,new Body(item,null),folder);
        var tx=new Revision(this){Next=next+1};
        tx.Move(child,parent,name);tx.Put(child,item);tx.Touch(parent,now);
        if(!folder)tx.CheckNewFile(allocation);
        tx.Publish();
        nodes.Add(child.Key,child);Link(parent,child);
        return child;
    }

    void CheckRemovable(Node node)
    {
        if(node==Root || !node.CanEdit)throw new WorkspaceRefused(STATUS_ACCESS_DENIED);
        if(!node.Linked)throw new WorkspaceRefused(STATUS_DELETE_PENDING);
        if(node.Children?.Count>0)throw new WorkspaceRefused(STATUS_DIRECTORY_NOT_EMPTY);
        if(admission is IExistingAdmission policy)policy.CheckRemoval(node.Key);
    }
    internal void Delete(Node node)
    {
        CheckRemovable(node);
        var tx=new Revision(this);
        tx.Remove(node);tx.Touch(node.Parent!,Now);
        tx.Publish();
        node.DeletePending=false;
        Unlink(node);
        if(node.Key>=FirstNew)nodes.Remove(node.Key);
    }

    internal void Rename(Node node,string target,bool replace)
    {
        if(node.DeletePending)throw new WorkspaceRefused(STATUS_DELETE_PENDING);
        if(node==Root || !node.Linked || !node.Body.Available)throw new WorkspaceRefused(STATUS_ACCESS_DENIED);
        var (parent,name)=Destination(target);
        var old=node.Parent!;
        var victim=parent.Child(name);
        if(victim==node && node.Name==name)return;
        if(victim!=null && victim!=node)
        {
            if(victim.DeletePending)throw new WorkspaceRefused(STATUS_DELETE_PENDING);
            if(!replace)throw new WorkspaceRefused(STATUS_OBJECT_NAME_COLLISION);
            if(victim.Folder || node.Folder || victim.Body==node.Body)
                throw new WorkspaceRefused(STATUS_ACCESS_DENIED);
            CheckRemovable(victim); // budget the combined replacement, not a separate deletion
        }
        CheckDestination(node,parent,name);
        var tx=new Revision(this);
        if(victim!=null && victim!=node)tx.Remove(victim);
        ulong stamp=Now;
        tx.Move(node,parent,name);
        tx.Put(node,node.Info with{Change=stamp});
        tx.Touch(old,stamp);
        if(old!=parent)tx.Touch(parent,stamp);
        tx.Publish();
        if(victim!=null && victim!=node)
        {
            Unlink(victim);
            if(victim.Key>=FirstNew)nodes.Remove(victim.Key);
        }
        Unlink(node);node.Name=name;Link(parent,node);
    }

    void Apply(Node node,WorkspaceContent value,long? admitted=null)
    {
        if(!node.Linked && node.Body.Links==0)throw new WorkspaceRefused(STATUS_DELETE_PENDING);
        if(!node.Body.Available)throw new WorkspaceRefused(STATUS_ACCESS_DENIED);
        if(node.Info==value)return;
        if(localSnapshot is {} prior && value.Data is {} file)
        {
            // Changing a file time, attributes or truncating on overwrite
            // preserves the admitted namespace just like a data write. The
            // sealed local policy must still approve the replacement row.
            long remaining=admitted??admission!.CheckLength(prior,value,file.Length);
            ReplaceLocalFile(prior,node,value,remaining);
            return;
        }
        var tx=new Revision(this);
        tx.Put(node,value);tx.Publish(admitted);
    }
    internal void Basic(Node node,uint attrs,ulong creation,ulong access,ulong write,ulong change,bool automatic=false)
    {
        if(admission!=null && node==Root)
        {
            if(automatic || attrs==uint.MaxValue && (creation|access|write|change)==0)return;
            throw new WorkspaceRefused(STATUS_ACCESS_DENIED);
        }
        if(attrs!=uint.MaxValue)CheckAttributes(attrs,node.Folder);
        if(Math.Max(Math.Max(creation,access),Math.Max(write,change))>(ulong)DateTime.MaxValue.ToFileTimeUtc())
            throw new WorkspaceRefused(STATUS_INVALID_PARAMETER);
        if(attrs!=uint.MaxValue && (attrs&ReadOnly)!=0 && node.Body.Deleting!=0)
            throw new WorkspaceRefused(STATUS_DELETE_PENDING);
        var old=node.Info;
        Apply(node,old with
        {
            Attributes=attrs==uint.MaxValue?old.Attributes:Attributes(attrs,node.Folder),
            Creation=creation==0?old.Creation:creation,
            Access=access==0?old.Access:access,
            Write=write==0?old.Write:write,
            Change=change==0?old.Change:change
        });
    }
    static void Writable(Node node,bool granted=false)
    {
        if(node.Folder)throw new WorkspaceRefused(STATUS_FILE_IS_A_DIRECTORY);
        if(!node.Body.Available || !granted && !node.CanEdit)throw new WorkspaceRefused(STATUS_ACCESS_DENIED);
        if(!node.Linked && node.Body.Links==0)throw new WorkspaceRefused(STATUS_DELETE_PENDING);
    }
    internal void Overwrite(Node node,uint attrs,bool replace,ulong allocation=0)
    {
        if((attrs&0x400U)!=0)throw new WorkspaceRefused(STATUS_NOT_SUPPORTED);
        if((attrs&ReadOnly)!=0 && node.Body.Deleting!=0)throw new WorkspaceRefused(STATUS_DELETE_PENDING);
        Writable(node);
        CheckAttributes(attrs,false);
        CheckEmptyAllocation(node,allocation);
        ulong now=Now;
        Apply(node,node.Info with{Data=WorkspaceData.Original(0),Write=now,Change=now,
            Attributes=Attributes((replace?attrs:node.Info.Attributes|attrs)|Archive,false)});
    }
    WorkspaceBaseRead? Source(Node n)=>n.Body.Source is {} e?(offset,destination)=>
        Catalog.Read(e,offset,destination):null;

    internal int Read(Node node,long offset,Span<byte> buffer)
    {
        if(node.Folder)throw new WorkspaceRefused(STATUS_FILE_IS_A_DIRECTORY);
        if(!node.Body.Available)throw new WorkspaceRefused(STATUS_FILE_CORRUPT_ERROR);
        Catalog.Verify(false);
        int n=node.Info.Data!.Read(log,Source(node),offset,buffer);
        if(Catalog.Faulted){buffer.Clear();throw new WorkspaceRefused(STATUS_DEVICE_NOT_CONNECTED);}
        return n;
    }
    internal void Write(Node node,long offset,ReadOnlySpan<byte> bytes,bool granted=false)=>
        WriteCore(node,offset,bytes.Length,bytes,null,granted);

    // WinFsp can deliver a single large operation. Budget for the whole
    // request first, copy a bounded window at a time and publish only once.
    internal void WriteBuffer(Node node,long offset,int count,Action<int,byte[],int> copy)=>
        WriteCore(node,offset,count,default,copy,true);

    void WriteCore(Node node,long offset,int count,ReadOnlySpan<byte> bytes,Action<int,byte[],int>? copy,bool granted)
    {
        Writable(node,granted);
        if(count<0 || offset<0 || offset>long.MaxValue-count)throw new WorkspaceRefused(STATUS_FILE_TOO_LARGE);
        if(count==0)return;
        CheckDataCost(node,node.Info.Data!.WriteCost(offset,count));
        var approved=CheckLength(node,Math.Max(node.Length,offset+count),offset,count);
        long before=log.FileBytes;
        byte[]? scratch=null;
        try
        {
            var data=node.Info.Data!;
            var source=Source(node);
            if(copy==null)data=data.Write(log,source,offset,bytes,Wide);
            else
            {
                const int window=1024*1024;
                scratch=System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Min(window,count));
                for(int pos=0;pos<count;)
                {
                    // Internal boundaries must never split a workspace page.
                    // Otherwise two appends could be charged as one by WriteCost.
                    int n=Math.Min(count-pos,window-(int)((offset+pos)%WorkspaceData.Page));
                    copy(pos,scratch,n);
                    data=data.Write(log,source,offset+pos,scratch.AsSpan(0,n),Wide);
                    pos+=n;
                }
            }
            PublishData(node,data,approved);
        }
        catch
        {
            log.AbortIfAppended(before);
            throw;
        }
        finally{if(scratch!=null)System.Buffers.ArrayPool<byte>.Shared.Return(scratch,true);}
    }
    internal void Resize(Node node,long size,bool granted=false)
    {
        Writable(node,granted);
        if(size<0)throw new WorkspaceRefused(STATUS_INVALID_PARAMETER);
        if(size==node.Length)return;
        CheckDataCost(node,node.Info.Data!.ResizeCost(size));
        var approved=CheckLength(node,size);
        long before=log.FileBytes;
        try{PublishData(node,node.Info.Data!.Resize(log,Source(node),size),approved);}
        catch
        {
            log.AbortIfAppended(before);
            throw;
        }
    }

    static WorkspaceContent DataChange(Node node,ulong now)=>node.Info with
        {Write=now,Change=now,Attributes=Attributes(node.Info.Attributes|Archive,false)};

    void PublishData(Node node,WorkspaceData data,AdmittedData? approved)
    {
        if(approved is {} check && check.Length!=data.Length)throw Invalid();
        var info=approved?.Info??DataChange(node,Now);
        Apply(node,info with{Data=data},approved?.Remaining);
    }
}

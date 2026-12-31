using Apfs.Core;
using Apfs.Mount;
using Node=Apfs.Mount.WorkspaceTree.Node;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal string Digest=>DigestWithCancellation(default);
    internal string DigestWithCancellation(CancellationToken cancel,Action<long,long>? progress=null)
        =>image.Hash(cancel,progress);

    internal string WorkspaceId(CancellationToken cancel=default)=>new SourceBinding(this,cancel).Identity;

    // One digest pass for this pinned input and this replay. The caller
    // cannot substitute a digest or a different catalog. Publication still
    // requires an independent readback of the original file.
    internal sealed class SourceBinding
    {
        internal ExistingVolume Source {get;}
        // Sha256, Layout and all update offsets belong to the bounded APFS
        // partition. The session and the journal bind the entire stored file.
        internal string Sha256 {get;}
        internal NativeDiskLayout? SourceDisk {get;}
        internal string StoredSha256 {get;}
        internal ReopenDisk? DiskReference=>SourceDisk is {} disk?new(disk,Sha256):null;
        internal long StoredBytes=>SourceDisk?.DiskBytes??Source.Length;
        internal long SeedBytes=>checked((Layout?.RequiredBytes??Source.Length)+(StoredBytes-Source.Length));
        internal string Identity {get;}
        internal CopyLayout? Layout {get;}
        internal Apfs.Core.Catalog Dispatch {get;}
        readonly Session? owner;

        internal SourceBinding(ExistingVolume source,CancellationToken cancel,Action<long,long>? progress=null,
            bool planCopy=false)
        {
            cancel.ThrowIfCancellationRequested();
            Source=source;
            Dispatch=source.View;
            var part=DiskLayout.Read(source.image).Single();
            var box=new Container(source.image,cancel);
            Need(box.Latest.Xid==source.Checkpoint.Xid && box.Latest.Block==source.Checkpoint.Block,
                "workspace checkpoint");
            if(planCopy && !FlatSize(source.Length))Layout=new(source,cancel,progress);
            Sha256=Layout?.Digest??source.DigestWithCancellation(cancel,progress);
            StoredSha256=Sha256;
            Identity=Session.FlatWorkspaceIdentity(part,box,source.View,Sha256,cancel);
        }

        internal SourceBinding(ExistingVolume source,Session session,string path,CancellationToken cancel,
            Action<long,long>? progress=null):this(source,cancel,progress,planCopy:true)
        {
            owner=session;
            Dispatch=owner.BindExisting(path,this,cancel);
        }

        internal SourceBinding(ImageSource file,Session? session,CancellationToken cancel,
            Action<long,long>? progress)
        {
            var disk=new DiskBinding(file,cancel,progress,planCopy:true);
            Source=disk.Source;
            SourceDisk=disk.Layout;
            Layout=disk.Copy;
            Identity=disk.Identity;
            Sha256=disk.PartitionSha256;
            StoredSha256=disk.DiskSha256;
            owner=session;
            Dispatch=owner?.BindExisting(file.PathName,this,cancel)??Source.View;
        }

        internal void Confirm()=>owner?.ConfirmExisting(Dispatch,StoredSha256);
    }

    // Keep the APFS identity independent of the workspace name key.
    // Several distinct name keys can share one file and one data stream.
    internal sealed record Binding(ulong File,ulong Parent,string Name,string Raw,
        bool Folder,int Links,WorkspaceContent Info);

    // Called under the workspace dispatcher's barrier after the log was
    // flushed. An attached session can also persist the verified plan.
    internal sealed partial class Editor
    {
        readonly object gate=new();
        readonly WorkspaceTree live;
        readonly WorkspaceLog log;
        readonly ExistingVolume original;
        ExistingVolume current;
        Dictionary<ulong,Binding> accepted;
        long generation;
        string seal;
        internal ulong Xid {get{lock(gate)return current.Checkpoint.Xid;}}
        internal long Generation {get{lock(gate)return generation;}}
        internal byte[] Snapshot(){lock(gate)return current.image.ToArray();}
        internal ExistingVolume Current{get{lock(gate)return current;}}

        internal Editor(ExistingVolume source,WorkspaceTree tree,CancellationToken cancel=default)
            :this(source,tree,null,cancel){}

        // Rebase one complete, independently checked journal on its
        // original image. Never resume an intermediate APFS output as if
        // it were the input that assigned the workspace's name keys.
        internal static ExistingVolume Rebuild(ExistingVolume source,WorkspaceLog log,
            WorkspaceReceipt receipt,CancellationToken cancel=default)
        {
            var binding=new SourceBinding(source,cancel);
            return Replay(source,binding.Identity,log,receipt,cancel,false);
        }

        // Only the save owner can borrow the record pages. It must keep both
        // checked inputs open through the last copy and receipt verification.
        internal static ExistingVolume BorrowReplay(SourceBinding binding,WorkspaceLog log,
            WorkspaceReceipt receipt,CancellationToken cancel)
            =>Replay(binding.Source,binding.Identity,log,receipt,cancel,true);

        static ExistingVolume Replay(ExistingVolume source,string identity,WorkspaceLog log,
            WorkspaceReceipt receipt,CancellationToken cancel,bool borrow)
        {
            cancel.ThrowIfCancellationRequested();
            Need(log.IsReadOnlyOriginal && log.RecoveredTailBytes==0 && receipt.SourceId==log.SourceIdentity &&
                receipt.Generation==log.Generation && receipt.Bytes==log.FileBytes,"unbound journal receipt");
            Need(log.SourceIdentity==identity,"unbound source image");
            log.StartFingerprint(cancel);
            Need(log.Fingerprint==receipt.Sha256,"journal differs from saved check");
            log.VerifyCommitted(cancel,receipt.Sha256);
            var tree=new WorkspaceTree(source.View,log,static ()=>0,cancel,imageAttributes:true);
            var editor=new Editor(source,tree,receipt,cancel);
            editor.Apply(true,cancel,null,borrow);
            Need(editor.generation==receipt.Generation && editor.seal==receipt.Sha256,"journal changed on replay");
            return editor.current;
        }

        Editor(ExistingVolume source,WorkspaceTree tree,WorkspaceReceipt? receipt,CancellationToken cancel,
            SourceBinding? binding=null)
        {
            original=current=source;
            live=tree;
            log=tree.CommittedLog;
            Need(ReferenceEquals(tree.Catalog,binding?.Dispatch??original.View) && !tree.Failed && log.RecoveredTailBytes==0 &&
                (binding==null || ReferenceEquals(binding.Source,original) && receipt==null) &&
                (receipt!=null || log.Generation==0 && log.SourceIdentity==(binding?.Identity??original.WorkspaceId(cancel))),
                "unbound starting workspace");
            if(receipt==null)log.StartFingerprint(cancel);
            seal=log.Fingerprint??throw new InvalidDataException("Missing opening journal fingerprint.");
            Need(receipt==null || seal==receipt.Sha256,"journal differs from saved check");
            if(receipt==null)log.VerifyCommitted(cancel,seal);
            var nodes=receipt==null?Compare(tree.Replay(tree.Catalog,cancel),true,cancel):
                WorkspaceTree.SourceNodes(original.View,tree.ImageAttributes,cancel).Values.ToList();
            accepted=[];
            foreach(var n in nodes)
            {
                var entry=tree.Catalog.Find(n.Path);
                Need(entry!=null && entry.ObjectId==n.Body.Source?.ObjectId &&
                    entry.IsFolder==n.Folder && n.Key<WorkspaceTree.FirstNew,"workspace source identity");
                accepted.Add(n.Key,new(entry!.ObjectId,n.Parent?.Key??0,n.Name,entry.OriginalName,
                    n.Folder,n.Body.Links,n.Info));
            }
        }

        List<Node> Compare(WorkspaceTree saved,bool final,CancellationToken cancel)
        {
            var pending=new Queue<(Node,Node)>();
            pending.Enqueue((live.Root,saved.Root));
            var ordered=new List<Node>();
            while(pending.TryDequeue(out var pair))
            {
                cancel.ThrowIfCancellationRequested();
                var (a,b)=pair;
                Need(a.Key==b.Key && a.Name==b.Name && a.Folder==b.Folder &&
                    a.Parent?.Key==b.Parent?.Key && a.Children?.Count==b.Children?.Count &&
                    a.Body.Links==b.Body.Links && a.Body.Source==b.Body.Source &&
                    (!final || !a.DeletePending && a.Body.Deleting==0) &&
                    WorkspaceProjection.Same(a.Info,b.Info),"live and committed workspaces differ");
                ordered.Add(b);
                if(b.Children==null)continue;
                for(int i=0;i<b.Children.Count;i++)
                {
                    var left=a.Children!.Values[i];
                    var right=b.Children.Values[i];
                    Need(left.Parent==a && right.Parent==b && a.Children.Keys[i]==left.Name &&
                        b.Children.Keys[i]==right.Name,"workspace directory ownership");
                    pending.Enqueue((left,right));
                }
            }
            return ordered;
        }

        public void Flush(bool final)=>Flush(final,default);

        internal void Flush(bool final,CancellationToken cancel)=>Apply(final,cancel,null);

        void Apply(bool final,CancellationToken cancel,FreshImageFile.ExistingStage? target,bool borrow=false,
            Action<Revision.Publication?,ExistingVolume,CancellationToken>? record=null)
        {
            lock(gate)
            {
                cancel.ThrowIfCancellationRequested();
                Need(record==null || target==null && !borrow,"exclusive recorded publication");
                long revision=log.Generation;
                string digest=log.Fingerprint??throw new InvalidDataException("Missing journal fingerprint.");
                Need(!live.Failed && revision>=generation && (revision!=generation || seal==digest),
                    "journal regressed or changed");
                log.VerifyCommitted(cancel,digest);
                var saved=live.Replay(live.Catalog,cancel);
                var nodes=Compare(saved,final,cancel);
                if(revision==generation)
                {
                    if(target!=null)Persist(target,null,current,final,revision,digest,cancel);
                    if(record!=null)
                    {
                        record(null,current,cancel);
                        Stable(revision,digest,cancel);
                    }
                    return;
                }
                var state=BindNames(nodes);
                ulong stamp=Stamp(nodes);
                var journal=borrow?Revision.JournalUse.Replay:
                    target!=null?Revision.JournalUse.Active:Revision.JournalUse.None;
                var next=Revision.Project(current,accepted,state,saved,nodes,stamp,cancel,journal);
                var publication=next==null?null:new Revision.Publication(next);
                var updated=publication?.Verified??current;
                Validate(updated,saved,nodes,state,cancel);
                log.VerifyCommitted(cancel,digest);
                Need(!live.Failed && revision==log.Generation && digest==log.Fingerprint,"unstable journal");
                cancel.ThrowIfCancellationRequested();
                if(target!=null)Persist(target,publication,updated,final,revision,digest,cancel);
                if(record!=null)
                {
                    record(publication,updated,cancel);
                    Stable(revision,digest,cancel);
                }
                current=updated;
                accepted=state;
                generation=revision;
                seal=digest;
            }
        }

        ulong Stamp(List<Node> nodes)
        {
            ulong stamp=current.TimeFloor();
            Need(stamp<=(ulong)long.MaxValue-3,"transaction clock exhausted");
            stamp++;
            foreach(var n in nodes)
            {
                if(accepted.TryGetValue(n.Key,out var prior) && WorkspaceProjection.Same(prior.Info,n.Info))continue;
                var old=n.Body.Source?.Inode;
                stamp=Math.Max(stamp,WorkspaceProjection.Time(n.Info.Change,old?.Changed));
                stamp=Math.Max(stamp,WorkspaceProjection.Time(n.Info.Write,old?.Modified));
            }
            return stamp;
        }

        static void Validate(ExistingVolume output,WorkspaceTree saved,List<Node> nodes,
            Dictionary<ulong,Binding> state,CancellationToken cancel)
        {
            var view=output.View;
            Need(view.Root.Descendants().Count()==nodes.Count-1,"checkpoint path count");
            var actual=new byte[65536];
            var expected=new byte[65536];
            var seen=new HashSet<ulong>();
            foreach(var n in nodes)
            {
                cancel.ThrowIfCancellationRequested();
                var e=view.Find(n.Path.Normalize());
                var binding=state[n.Key];
                Need(e!=null && e.ObjectId==binding.File && e.OriginalName==binding.Raw && e.IsFolder==n.Folder &&
                    (n.Parent==null || e.Parent?.ObjectId==state[binding.Parent].File) &&
                    (n.Folder || e.Length==n.Length && e.Readable==n.Body.Available),"published path or size");
                if(saved.ImageAttributes && n.Parent!=null)
                    Need((e!.Inode?.IsHidden==true)==((n.Info.Attributes&WorkspaceTree.Hidden)!=0),
                        "published visibility differs from journal");
                if(saved.ImageAttributes && n.Parent!=null &&
                    ((n.Info.Attributes&WindowsFileHints.Mask)!=0 || e!.Attributes.Count>0))
                    Need(WindowsFileHints.ReadExisting(view,e!,cancel)==(n.Info.Attributes&WindowsFileHints.Mask),
                        "published hints differ from journal");
                if(saved.ImageAttributes && !n.Folder && e!.Readable)
                    Need((e.Inode?.Mode==WorkspaceTree.ReadOnlyFileMode)==
                        ((n.Info.Attributes&WorkspaceTree.ReadOnly)!=0),"published mode differs from journal");
                if(n.Folder || !e!.Readable || !seen.Add(e.ObjectId))continue;
                for(long offset=0;offset<n.Length;offset+=actual.Length)
                {
                    cancel.ThrowIfCancellationRequested();
                    int take=(int)Math.Min(actual.Length,n.Length-offset);
                    var chunk=actual.AsSpan(0,take);
                    view.Read(e,offset,chunk);
                    Need(saved.Read(n,offset,expected.AsSpan(0,take))==take &&
                        chunk.SequenceEqual(expected.AsSpan(0,take)),"published data differs from journal");
                }
            }
            view.Verify(true,cancel);
        }
    }

    internal sealed partial class Revision
    {
        internal enum JournalUse { None,Active,Replay }

        internal static Revision? Project(ExistingVolume current,Dictionary<ulong,Binding> accepted,
            Dictionary<ulong,Binding> target,WorkspaceTree? saved,List<Node> nodes,ulong stamp,
            CancellationToken cancel,JournalUse journal=JournalUse.None)
        {
            var plan=new Revision(current,stamp,cancel);
            bool retainJournal=journal!=JournalUse.None;
            if(retainJournal)
            {
                Need(saved!=null,"missing pinned journal");
                long limit=journal==JournalUse.Replay?ReplayLimit(current.Length):JournalLimit(current.Length);
                plan.payloadLimit=checked((int)(limit/B));
            }
            foreach(var binding in accepted.Values)plan.BindAttributes(binding);
            var names=plan.Reconcile(accepted,target,nodes);
            var changed=new HashSet<ulong>();
            // Bound the aggregate data before planning each stream. TakePage
            // still checks each changed page against both allocation maps.
            plan.remainingData=(long)(current.DataPages+current.FreePages)*B;
            foreach(var n in nodes)
            {
                cancel.ThrowIfCancellationRequested();
                var b=target[n.Key];
                accepted.TryGetValue(n.Key,out var before);
                if(!names.Contains(n.Key) && before!=null && WorkspaceProjection.Same(before.Info,n.Info))continue;
                if(!changed.Add(b.File))continue;
                Need(WorkspaceTree.ExistingAttributes(n.Info.Attributes,n.Folder),"unsupported attribute change");
                bool data=before==null?n.Length!=0:!WorkspaceProjection.Same(n.Info with{Data=before.Info.Data},n.Info);
                if(n.Folder)
                {
                    if(!names.Contains(n.Key))plan.TouchDirectory(b.File,0);
                }
                else if(data)
                {
                    Need(n.Length>=0 && n.Length<=current.Length,"edited file exceeds capacity");
                    if(saved==null)plan.ChargeStream(plan.CheckStream(b.File),before?.Info.Data,n.Info.Data!);
                    else plan.Replace(b.File,[],journal:new(before?.Info.Data,n.Info.Data!,
                        (at,buffer)=>saved.Read(n,at,buffer),retainJournal?saved.CommittedLog:null));
                }
                else if(!names.Contains(n.Key))plan.TouchFile(b.File);
                plan.CopyMetadata(b.File,n,before);
            }
            return changed.Count==0 && names.Count==0?null:plan;
        }

        void CopyMetadata(ulong id,Node n,Binding? before)
        {
            var inode=Inode(id).Value;
            // Do not clear a source hint which the opening view never
            // exposed. Hidden is a BSD flag, separate from internal_flags.
            static uint Visibility(WorkspaceContent info)=>
                (info.Attributes&WorkspaceTree.Hidden)!=0?InodeInfo.HiddenFlag:0;
            ReadOnlySpan<byte> disk=inode;
            uint flags=Visibility(n.Info);
            Need(disk.U32(68)==(before==null?0:Visibility(before.Info)) && (id!=2 || flags==0),
                "unbound visibility change");
            W32(inode,68,flags);
            if(!n.Folder)CopyMode(inode,n.Info,before);
            CopyHints(id,n.Info,before);
            var old=n.Body.Source?.Inode;
            W64(inode,16,WorkspaceProjection.Time(n.Info.Creation,old?.Created));
            W64(inode,24,WorkspaceProjection.Time(n.Info.Write,old?.Modified));
            W64(inode,32,WorkspaceProjection.Time(n.Info.Change,old?.Changed));
            W64(inode,40,WorkspaceProjection.Time(n.Info.Access,old?.Accessed));
        }
    }
}

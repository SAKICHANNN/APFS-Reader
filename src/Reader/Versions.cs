using Apfs.Core;
namespace Apfs.Reader;

public sealed record VersionPoint(ulong Checkpoint,ulong VolumeXid,ulong? Snapshot,string? SnapshotName,
    bool Historical,bool Partial,int MissingBranches,int MissingRecords,int UnreachableFiles,IndexProtection? Protection)
{
    internal static VersionPoint Capture(View view,Catalog cat)=>new(view.Selection.Checkpoint.Xid,cat.Volume.Xid,
        cat.Snapshot?.Xid,cat.Snapshot?.Name,cat.Historical,cat.Partial,cat.Log.Count("tree.branch"),
        cat.Log.Count("entry.missing"),cat.Stats.UnreachableFiles,cat.IndexProtection);
    public string Label=>(Snapshot is ulong xid?$"快照 {xid}":$"检查点 {Checkpoint}")+
        (Historical?" · 历史":"")+(Partial?" · 部分目录":"");
}

public sealed partial class VersionComparison
{
    internal View ReferenceView {get;}
    internal Catalog ReferenceTree {get;}
    internal Catalog CurrentTree {get;}
    internal Restrictions? AccessAtComparison {get;}
    internal Restrictions? ReferenceAccess {get;}
    internal ulong ReviewRevision {get;}
    public VersionPoint Reference {get;}
    public VersionPoint Current {get;}
    public VersionDiff Diff {get;}
    public Guid VolumeId=>CurrentTree.Volume.Uuid;
    public CatalogStats CurrentStats=>CurrentTree.Stats;
    public CatalogStats ReferenceStats=>ReferenceTree.Stats;
    public Guid ContainerId=>ReferenceView.Container.Uuid;
    public VersionRow? FindReference(string path)
    {
        var item=ReferenceTree.Find(path);
        return item==null?null:Diff.Rows.FirstOrDefault(r=>ReferenceEquals(r.Reference,item));
    }
    internal VersionComparison(View baseline,Catalog reference,View active,Catalog current,VersionDiff diff,ulong revision)
    {
        ReferenceView=baseline;ReferenceTree=reference;CurrentTree=current;
        Reference=VersionPoint.Capture(baseline,reference);Current=VersionPoint.Capture(active,current);
        AccessAtComparison=current.Access.State;ReferenceAccess=reference.Access.State;Diff=diff;ReviewRevision=revision;
    }
}

public sealed record VersionHashes(string ReferenceSha256,string CurrentSha256)
{
    public bool Same=>ReferenceSha256==CurrentSha256;
}

public sealed partial class Session
{
    // Per partition and volume. Never mix equal UUIDs in different partitions or
    // equate a directory in another volume with this directory.
    readonly Dictionary<Partition,string> guards=new(ReferenceEqualityComparer.Instance);
    readonly Dictionary<(Partition Part,Guid Uuid,ulong Id),IndexCoverage> footprints=[];
    ulong revision;
    int recordedRanges;

    void CheckIdentity(Partition partition,Container container)
    {
        if(guards.TryGetValue(partition,out var identity) && identity!=container.CheckpointIdentity)
        {
            var error=new IOException("再次打开的分区与本次会话的检查点记录不一致，已停止。");
            imageFailure=true;
            if(Catalog!=null)Catalog.Invalidate(error);else Fail(error.Message);
            throw error;
        }
    }
    IndexCoverage? Observations(View view,Catalog tree)
    {
        CheckIdentity(view.Partition,view.Container);
        return footprints.GetValueOrDefault((view.Partition,tree.Volume.Uuid,tree.Volume.Id));
    }

    void RestrictOlder(View view,Catalog tree,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        if(Observations(view,tree) is {} prior && prior.Highest>tree.Volume.Xid)
            tree.Access.Protect(tree,prior.NewerThan(tree.Volume.Xid,cancel),prior.Highest,cancel,progress);
    }
    void RememberIndex(View view,Catalog tree,CancellationToken cancel)
    {
        var prior=Observations(view,tree);
        var v=tree.Volume;
        int other=recordedRanges-(prior?.Count??0);
        var combined=tree.Metadata.Observe(prior,v.Xid,IndexCoverage.MaxRuns-other,cancel);
        if(ReferenceEquals(combined,prior))return;
        var identity=view.Container.CheckpointIdentity;
        cancel.ThrowIfCancellationRequested();
        guards[view.Partition]=identity;
        footprints[(view.Partition,v.Uuid,v.Id)]=combined;
        recordedRanges=other+combined.Count;
        revision++;
    }

    public IReadOnlyList<Snapshot> ComparableSnapshots(CancellationToken cancel=default)
    {
        lock(gate)
        {
            EnsureCanChange();
            if(Active==null || Catalog==null)throw new InvalidOperationException("请先读取卷。");
            var current=Catalog;
            var volume=current.Snapshot?.Origin??current.Volume;
            current.Verify(true,cancel);
            try
            {
                return Active.Selection.GetSnapshots(volume,cancel)
                    .Where(s=>s.Xid!=current.Snapshot?.Xid && s.Flags==0).ToArray();
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException)
            {
                current.Invalidate(e);throw;
            }
            finally{if(!current.Faulted && !cancel.IsCancellationRequested)current.Verify(true,cancel);}
        }
    }

    // A null checkpoint stays inside the currently selected checkpoint.
    // A null snapshot selects its ordinary volume, including when comparing from a snapshot.
    public VersionComparison CompareVersions(ulong? fromCheckpoint=null,ulong? fromSnapshot=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        lock(gate)
        {
            EnsureCanChange();
            if(Active==null || Catalog==null)throw new InvalidOperationException("请先读取要对照的卷。");
            var active=Active;var current=Catalog;
            var checkpoint=fromCheckpoint??active.Selection.Checkpoint.Xid;
            if(checkpoint==active.Selection.Checkpoint.Xid && fromSnapshot==current.Snapshot?.Xid)
                throw new ArgumentException("请选择另一个检查点或快照。");
            current.Verify(true,cancel);
            try
            {
                var baseline=active;
                if(checkpoint!=active.Selection.Checkpoint.Xid)
                {
                    var cp=active.Container.Checkpoints.SingleOrDefault(c=>c.Xid==checkpoint)
                        ??throw new InvalidDataException("未找到指定的对照检查点。");
                    baseline=new(this,active.Partition,active.Container,active.Container.Inspect(cp,cancel,progress));
                }
                var selection=baseline.Selection;
                var volume=RequireSameVolume(selection.Volumes,current.Volume);
                Catalog reference;
                if(fromSnapshot is ulong xid)
                {
                    var snap=selection.GetSnapshots(volume,cancel).SingleOrDefault(s=>s.Xid==xid)
                        ??throw new InvalidDataException("对照检查点内没有这个快照。");
                    reference=selection.Read(snap,cancel,progress);
                }
                else reference=selection.Read(volume,cancel,progress);
                RestrictOlder(baseline,reference,cancel,progress);
                if(reference.Volume.Xid>current.Volume.Xid)
                    current.Access.Protect(current,reference.Metadata,reference.Volume.Xid,cancel,progress);
                RememberIndex(baseline,reference,cancel);
                var diff=VersionDiff.Run(reference.Root,current.Root,cancel,progress);
                current.Verify(true,cancel);
                cancel.ThrowIfCancellationRequested();
                return new(baseline,reference,active,current,diff,revision);
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException)
            {
                current.Invalidate(e);throw;
            }
            catch(Exception e) when(e is InvalidDataException or NotSupportedException or OverflowException)
            {
                // A corrupt earlier tree alone must not displace a good current tree.
                current.Verify(true,cancel);throw;
            }
        }
    }

    internal static VolumeHeader RequireSameVolume(IReadOnlyList<VolumeHeader> candidates,VolumeHeader origin)
    {
        var found=candidates.Where(v=>v.Id==origin.Id || v.Uuid==origin.Uuid).Take(2).ToArray();
        if(origin.Uuid==Guid.Empty || found.Length!=1 || found[0].Id!=origin.Id || found[0].Uuid!=origin.Uuid ||
            found[0].CaseSensitive!=origin.CaseSensitive)
            throw new InvalidDataException("无法在对照检查点中唯一确认同一个卷。");
        return found[0];
    }

    /// Result validity, without reading any file or device. Check again before an action.
    public bool ReviewStillApplies(VersionComparison pair)
    {
        lock(gate)
        {
            return !disposed && !Failed && !pair.ReferenceTree.Faulted && Catalog!=null && ReferenceEquals(pair.CurrentTree,Catalog) &&
                ReferenceEquals(pair.ReferenceView.Session,this) &&
                ReferenceEquals(pair.ReferenceView.Container,Active?.Container) &&
                ReferenceEquals(pair.AccessAtComparison,Catalog.Access.State) &&
                ReferenceEquals(pair.ReferenceAccess,pair.ReferenceTree.Access.State) &&
                pair.ReviewRevision==revision;
        }
    }
    void EnsureComparison(VersionComparison pair,CancellationToken cancel)
    {
        EnsureCanChange();
        cancel.ThrowIfCancellationRequested();
        if(!ReviewStillApplies(pair))
            throw new InvalidOperationException("当前卷或读取限制已变化，请重新对照。");
        pair.CurrentTree.Verify(true,cancel);
    }

    /// Reads both data forks twice. Equality applies to the bytes available now, not to a historical backup.
    public VersionHashes CompareFile(VersionComparison pair,VersionRow row,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)
    {
        lock(gate)
        {
            EnsureComparison(pair,cancel);
            if(!row.CanHash || !pair.Diff.Rows.Contains(row))
                throw new ArgumentException("请选择此次对照中两边都可读的普通文件。");
            var reference=pair.ReferenceTree;
            var current=pair.CurrentTree;
            try
            {
                string a=Hash(reference,row.Reference!,0);
                string b=Hash(current,row.Current!,1);
                if(!reference.ConfirmReads(a,Hash(reference,row.Reference!,2)) ||
                   !current.ConfirmReads(b,Hash(current,row.Current!,3)))
                    throw new IOException("同一版本的两次读取不一致，已停止。");
                cancel.ThrowIfCancellationRequested();
                return pair.Remember(row,new(a,b));
            }
            catch(Exception e) when(reference.Faulted || e is IOException or UnauthorizedAccessException)
            {
                current.Invalidate(e);throw;
            }

            string Hash(Catalog tree,Entry file,int pass)
            {
                var step=$"复核{(pass%2==0?"对照":"当前")}文件 · {pass+1}/4";
                progress?.Report(new(step,0,file.Length));
                return tree.ComputeHash(file,cancel,n=>progress?.Report(new(step,n,file.Length)));
            }
        }
    }

    /// Switch only on explicit request. Adopt the exact verified tree, preserving aliases and object identity.
    public Catalog OpenReference(VersionComparison pair,CancellationToken cancel=default)
    {
        lock(gate)
        {
            EnsureComparison(pair,cancel);
            var reference=pair.ReferenceTree;
            try{reference.Verify(true,cancel);}
            catch(Exception e) when(reference.Faulted){pair.CurrentTree.Invalidate(e);throw;}
            cancel.ThrowIfCancellationRequested();
            Detach();
            Active=pair.ReferenceView;
            reference.Invalidated+=Fail;
            return Catalog=reference;
        }
    }
}

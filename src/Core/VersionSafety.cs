namespace Apfs.Core;

/// File-system or object-map pages from a later version can occupy old file ranges.
/// A collision is reason to deny the stale layout, not evidence of when or why bytes changed.
public sealed record IndexProtection(ulong ThroughVolumeXid,int BlockedStreams,int BlockedFiles,
    int BlockedAttributes,int BlockedCandidates);

internal sealed partial class IndexCoverage
{
    internal bool Overlaps(ExtentData stream,CancellationToken cancel)
    {
        int i=0;
        foreach(var run in stream.Parts)
        {
            if((i++&4095)==0)cancel.ThrowIfCancellationRequested();
            if(run.Physical==0)continue;
            long first=run.Physical/size,end=checked(first+run.Count/size);
            if(Intersects(first,end))return true;
        }
        return false;
    }

    internal HashSet<ExtentData> Find(Catalog earlier,CancellationToken cancel,IProgress<ScanProgress>? progress=null)
    {
        HashSet<ExtentData> seen=[],conflicts=[];
        long count=0;
        void Inspect(ExtentData? item)
        {
            if(item==null || item.Allocated==0 || !seen.Add(item))return;
            if(Overlaps(item,cancel))conflicts.Add(item);
        }
        void Check(Entry entry)
        {
            if((count++&2047)==0)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Report(new("检查旧文件与较新索引的区段重叠",count));
            }
            Inspect(entry.Data?.Mapping);
            Inspect(entry.Data?.HeaderMapping);
            foreach(var attr in entry.Attributes)Inspect(attr.Data?.Mapping);
        }
        Check(earlier.Root);
        foreach(var e in earlier.Root.Descendants())Check(e);
        foreach(var item in earlier.Detached.Items)Inspect(item.Data);
        cancel.ThrowIfCancellationRequested();
        return conflicts;
    }
}

internal sealed record IndexDecision(IndexProtection Report,HashSet<ExtentData> Conflicts);

/// One immutable publication of both independent checks. Shared aliases count as
/// paths, and a stream denied for two different reasons is subtracted only once.
internal sealed record Restrictions(SpaceDecision? Bitmap,IndexDecision? Index,
    CatalogStats Stats,DetachedStats Detached)
{
    internal static Restrictions Combine(Catalog catalog,SpaceDecision? bitmap,IndexDecision? index,CancellationToken cancel)
    {
        if(index==null && bitmap!=null)return new(bitmap,null,bitmap.Stats,bitmap.Detached);
        var blocked=index!.Conflicts;
        var other=bitmap?.Conflicts;
        int files=0,attrs=0,loose=0,allFiles=0,allLoose=0,visited=0;
        long bytes=0;
        void Visit(Entry e)
        {
            if((visited++&2047)==0)cancel.ThrowIfCancellationRequested();
            if(e.Data is {} main)
            {
                bool overlap=main.BlockedBy(blocked);
                if(overlap)files++;
                if(overlap || other!=null && main.BlockedBy(other)){allFiles++;bytes=checked(bytes+e.Length);}
            }
            foreach(var attr in e.Attributes)
                if(attr.Data?.Mapping is {} extra && blocked.Contains(extra))attrs++;
        }
        Visit(catalog.Root);
        foreach(var e in catalog.Root.Descendants())Visit(e);
        foreach(var e in catalog.Detached.Items)
        {
            bool overlap=blocked.Contains(e.Data);
            if(overlap)loose++;
            if(overlap || other?.Contains(e.Data)==true)allLoose++;
        }
        var stats=catalog.Initial;
        var detached=catalog.Detached.Stats;
        var report=index.Report with{BlockedStreams=blocked.Count,BlockedFiles=files,
            BlockedAttributes=attrs,BlockedCandidates=loose};
        return new(bitmap,index with{Report=report},
            stats with{ReadableFiles=stats.ReadableFiles-allFiles,Unavailable=stats.Unavailable+allFiles,
                VisibleBytes=stats.VisibleBytes-bytes},
            detached with{Eligible=detached.Eligible-allLoose,InvalidLayout=detached.InvalidLayout+allLoose});
    }
}

internal sealed class SpaceAccess
{
    Restrictions? decision;
    internal Restrictions? State=>Volatile.Read(ref decision);
    internal SpaceDecision? Current=>State?.Bitmap;
    internal string? Denial(ExtentData mapping)
    {
        var state=State;
        if(state?.Index?.Conflicts.Contains(mapping)==true)
            return "区段与较新版本中的索引位置或管理区重叠，已拦截该数据流。";
        if(state?.Bitmap?.Conflicts.Contains(mapping)==true)
            return "分配位图将这个数据流使用的块标为空闲，已停止提供该数据流。";
        return null;
    }
    internal void Publish(Catalog catalog,SpaceDecision next,CancellationToken cancel)
    {
        if(Current?.Fingerprint is {} previous && previous!=next.Fingerprint)
            throw new IOException("相同检查点的分配表在两次核对之间发生变化，已停止读取。");
        var combined=Restrictions.Combine(catalog,next,State?.Index,cancel);
        cancel.ThrowIfCancellationRequested();
        Volatile.Write(ref decision,combined);
    }
    internal void Protect(Catalog earlier,IndexCoverage index,ulong laterXid,CancellationToken cancel,
        IProgress<ScanProgress>? progress=null)
    {
        if(laterXid<=earlier.Volume.Xid)return;
        if(!ReferenceEquals(earlier.Access,this))throw new ArgumentException("不属于这个目录的保护范围。");
        if(Monitor.IsEntered(this) || !Monitor.TryEnter(this))
            throw new InvalidOperationException("该卷正在检查文件区段。");
        try
        {
            var blocked=index.Find(earlier,cancel,progress);
            if(blocked.Count==0)return;
            if(State?.Index is {} before)
            {
                if(blocked.IsSubsetOf(before.Conflicts))return;
                blocked.UnionWith(before.Conflicts);
                laterXid=Math.Max(laterXid,before.Report.ThroughVolumeXid);
            }
            var more=new IndexDecision(new(laterXid,0,0,0,0),blocked);
            var update=Restrictions.Combine(earlier,Current,more,cancel);
            earlier.Verify(true,cancel);
            cancel.ThrowIfCancellationRequested();
            Volatile.Write(ref decision,update);
        }
        finally{Monitor.Exit(this);}
    }
}

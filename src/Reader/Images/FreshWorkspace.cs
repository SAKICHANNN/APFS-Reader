using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using Node=Apfs.Mount.WorkspaceTree.Node;
using static Apfs.Reader.Images.FreshCatalog;

namespace Apfs.Reader.Images;

internal sealed partial class FreshImage
{
    internal Action<CancellationToken>? WorkspaceVerification {private get;init;}
    internal Action<Catalog,CancellationToken>? ValidateTree {get;init;}

    // Call after the last image byte, before publishing any output. The owner
    // keeps the session and the drained, exclusively held workspace alive.
    internal void VerifyWorkspace(CancellationToken cancel=default)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        (WorkspaceVerification??throw new InvalidOperationException("该镜像没有工作区核对记录。"))(cancel);
    }
}

// Offline reconstruction only. Reformat one complete, ordinary tree, never apply a
// journal to the source. The new volume has fresh UUIDs, root time and file IDs.
internal static class FreshWorkspace
{
    const int MiB=1<<20;
    const string SourceFormat="原镜像与本程序创建的标准单卷格式不一致。请保留原始 .apfs 镜像和工作区。"+
        "如果来源不支持另存，可重新挂载匹配的工作区，单独复制所需文件。";
    const string Keep="请保留原镜像和工作区文件，核对工作区日志。";
    static void Need(bool valid,string why,string? name=null)
    {
        if(!valid)throw new InvalidDataException(name==null?why:Shown(name)+why);
    }
    static InvalidDataException BlockError(Node node,Exception ex)=>
        new($"{Shown(node.Name)}的工作区数据块校验失败。{Keep}",ex);

    // Called under the dispatcher's state lock. Only a freshly validated
    // local drive is eligible. Build exactly the same layout as SaveFitted
    // without fetching a single byte of file data or creating a target.
    internal static SparseExport MeasureLocal(WorkspaceTree tree,long generation,long bytes,CancellationToken cancel)
    {
        void Current()
        {
            cancel.ThrowIfCancellationRequested();
            if(tree.Failed || tree.Generation!=generation || tree.StoredBytes!=bytes ||
                tree.CommittedLog.RecoveredTailBytes!=0 || tree.CommittedLog.Fingerprint==null ||
                tree.LocalItems==null ||
                tree.AdmissionSpace is not {CapacityBytes:LocalDrives.CapacityBytes or LocalDrives.EarlierCapacityBytes} ||
                tree.Catalog.Capacity!=((long)LocalDrives.StarterMiB<<20) || tree.Catalog.Root.Children.Count!=0)
                throw new IOException("The local drive changed. Refresh it and try again.");
        }
        Current();
        var catalog=tree.Catalog;
        Healthy(catalog);
        var saved=new WorkspaceTree(catalog,tree.CommittedLog,static ()=>0,cancel);
        var items=Plan(tree,saved,[],cancel);
        using var image=FreshImage.PlanExport(null,catalog.Volume.Name,Nanoseconds(WorkspaceTree.Now,null),items,
            static (_,_,_)=>throw new InvalidOperationException("An estimate cannot read file contents."),
            static _=>throw new InvalidOperationException("An estimate cannot publish an image."),
            static (_,_)=>throw new InvalidOperationException("An estimate cannot verify a stored image."),cancel);
        Current();
        return new SparseExport(image);
    }

    internal static FreshImage Export(Session session,WorkspaceTree tree,int? mib=null,CancellationToken cancel=default,
        WorkspaceReceipt? publication=null,bool fit=false)
    {
        if(fit && mib!=null)throw new ArgumentException("Choose a fixed size or automatic sizing.");
        var catalog=tree.Catalog;
        var log=tree.CommittedLog;
        long generation=tree.Generation,length=tree.StoredBytes;
        ulong xid=catalog.Volume.Xid;
        Need(publication==null?xid==1:xid is >=2 and <=int.MaxValue &&
            publication.SourceId==log.SourceIdentity && publication.Generation==generation &&
            publication.Bytes==length && publication.Sha256 is {Length:64} && publication.Sha256.All(char.IsAsciiHexDigit),
            SourceFormat);
        void Current()
        {
            cancel.ThrowIfCancellationRequested();
            Need(log.RecoveredTailBytes==0,"工作区日志末尾有未提交的数据，不能用较早的版本另存。"+Keep);
            Need(session.Device==null && session.Catalog==catalog && session.Mount==null && !session.Failed &&
                !tree.Failed && tree.Generation==generation && tree.StoredBytes==length,
                "来源或工作区已失效，或在另存期间发生了变化。请确认已卸载工作区，再核对原镜像和工作区。");
        }
        void Bound(CancellationToken token)
        {
            Current();
            Need(session.WorkspaceIdentity(token)==log.SourceIdentity,
                "工作区与所选镜像或卷不匹配。请使用创建工作区时的原镜像。");
            try{log.VerifyCommitted(token);}
            catch(InvalidDataException ex){throw new InvalidDataException("无法确认工作区日志的最新完整提交。"+Keep,ex);}
            if(publication==null)Healthy(catalog);
            else WorkspaceProjection.Healthy(catalog,xid);
            Current();
        }

        Bound(cancel);
        var view=session.Active!;
        var verification=session.ImageCheck!;
        Need(session.Layout.Count==1 && view.Partition.Start==0 && view.Partition.Length==catalog.Capacity &&
            verification.StoredBytes==catalog.Capacity && catalog.Capacity%MiB==0 &&
            view.Selection.Volumes.Count==1 && !view.Selection.Historical &&
            view.Selection.Checkpoint.Xid==xid && view.Container.Latest.Xid==xid,SourceFormat);
        int original=checked((int)(catalog.Capacity/MiB));
        if(publication==null)VerifyFormat(catalog,original,view.Container.Uuid,verification.StoredSha256,cancel,
            tree.ImageAttributes);
        else
        {
            // The receipt was checked against an independently supplied digest.
            // Bound() above re-read the session's pinned bytes and directory
            // mapping. Also require the native reader's stricter latest-only
            // checks on the same published bytes before copying any entry.
            var expected=new ReopenReceipt(catalog.Capacity,view.Container.Uuid,catalog.Volume.Uuid,
                catalog.Volume.Name,(int)xid,verification.StoredSha256);
            using var prior=ReopenSource.Open(session.Location,expected,cancel);
            prior.Verify(cancel);
        }
        Current();

        // The replay has separate node and content objects. Do not retain live
        // nodes as the output data provider, even for an unchanged source file.
        var saved=tree.Replay(catalog);
        var files=new Dictionary<ulong,Node>();
        var items=Plan(tree,saved,files,cancel);
        int Read(ulong id,long offset,Span<byte> dest)
        {
            Current();
            var file=files[id];
            int n;
            try{n=saved.Read(file,offset,dest);}
            catch(InvalidDataException ex) when(log.Faulted){throw BlockError(file,ex);}
            Current();
            return n;
        }
        void Finish(CancellationToken token)
        {
            Bound(token);
            Compare(tree,saved,token);
            // VerifyCommitted protects the manifest and commit chain. The
            // referenced data blocks have their own digests, verified by Read.
            var buffer=new byte[65536];
            foreach(var node in files.Values)
            {
                token.ThrowIfCancellationRequested();
                var data=node.Info.Data!;
                if(data.BlockCount==0)continue;
                foreach(var chunk in data.Blocks.Values)
                {
                    token.ThrowIfCancellationRequested();
                    try{log.Read(chunk,buffer.AsSpan(0,chunk.Length));}
                    catch(InvalidDataException ex){throw BlockError(node,ex);}
                }
            }
            Current();
        }

        ulong stamp=Nanoseconds(WorkspaceTree.Now,null);
        var result=FreshImage.PlanExport(fit?null:mib??original,catalog.Volume.Name,stamp,items,Read,
            Finish,(c,token)=>CheckContents(c,tree,items,files,stamp,token),cancel);
        try
        {
            CheckOutput(result,tree,items,files,stamp,cancel);
            result.VerifyWorkspace(cancel);
            return result;
        }
        catch{result.Dispose();throw;}
    }

    internal static void Healthy(Catalog c)
    {
        Need(!c.NeedsAttention && !c.Faulted && c.Snapshot==null && c.Volume is {Xid:1,Snapshots:0} &&
            c.VolumeSpace.Consistent && c.Allocations is {Complete:true,Conflicts:0,Unchecked:0} &&
            c.SpaceReview is {Checkpoint:1,Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} &&
            c.Stats is {PathsToReview:0,DifferentLinkCounts:0,FoldersWithGaps:0,UnreachableFiles:0},
            "卷版本、目录或空间分配未通过完整性检查。请保留原文件，核对镜像版本和空间分配。");
    }

    static void Component(string name)
    {
        // Windows projection normalizes to NFC and aliases longer components.
        Need(name.Length<=WindowsNames.MaxPreservedLength,"的名称过长。请在工作区中缩短名称，最多 240 个 UTF-16 代码单元。",name);
        Need(WorkspaceManifest.ValidName(name),"不能作为 Windows 文件名。请在工作区中改名后重试。",name);
        Need(name.IsNormalized(),"的 Unicode 名称在重新打开后会改变。请在工作区中改名，使用 NFC 形式或更简单的名称。",name);
    }

    internal static FreshItem Describe(Entry e)=>Describe(e,null);
    static FreshItem Describe(Entry e,Catalog? standalone)
    {
        Need(!e.Renamed && !e.NeedsNameReview,"的名称在 Windows 中无法原样显示。请保留原镜像，单独复制所需文件。",e.Name);
        uint hints=standalone==null || e.Attributes.Count==0?0:WindowsFileHints.Read(standalone,e);
        Need(e.Inode!=null && !e.UsesCompression && (e.Attributes.Count==0 || hints!=0) &&
            e.Problem==null && e.MissingBranches==0 && (e.IsFolder || e.Readable && e.VisibleNames==1),
            "无法作为普通文件或文件夹完整保存。请保留原镜像并核对链接、压缩和附加属性。",e.Name);
        if(e.Parent!=null)Component(e.Name);
        var i=e.Inode!;
        bool readOnly=standalone!=null && !e.IsFolder && e.Parent!=null && i.Mode==WorkspaceTree.ReadOnlyFileMode;
        Need(i.Owner==1000 && i.Group==1000 && (readOnly || i.Mode==(e.IsFolder?0x41ed:0x81a4)) &&
            (i.BsdFlags==0 || standalone!=null && e.Parent!=null && i.BsdFlags==InodeInfo.HiddenFlag) &&
            i.WriteGeneration==0 && i.ReferenceCount==(e.IsFolder?e.Children.Count:1),
            "的权限、所有者或链接信息不符合本程序的标准卷格式。请保留原镜像，单独复制所需文件。",e.Name);
        return new(e.ObjectId,e.Parent?.ObjectId??1,e.Name,e.IsFolder,e.Length,
            i.Created.Word,i.Modified.Word,i.Changed.Word,i.Accessed.Word,i.IsHidden,readOnly,hints);
    }

    // Prove byte equality to this writer's canonical layout, including the
    // otherwise invisible private directory, unknown fields and unused space.
    internal static void VerifyFormat(Catalog c,int mib,Guid container,string expected,CancellationToken cancel,
        bool standaloneAttributes=false)
    {
        var root=Describe(c.Root);
        var byId=new Dictionary<ulong,Entry>();
        foreach(var e in c.Root.Descendants())
        {
            cancel.ThrowIfCancellationRequested();
            Need(byId.Count<100_000 && byId.TryAdd(e.ObjectId,e),SourceFormat);
        }
        int Read(ulong id,long offset,Span<byte> dest)
        {
            c.Read(byId[id],offset,dest);
            return dest.Length;
        }
        FreshImage Rebuild()
        {
            var entries=byId.Values.Select(e=>Describe(e,standaloneAttributes?c:null)).ToArray();
            // A layout failure here concerns the original, not the requested
            // destination capacity. Keep entry-specific diagnostics above.
            try{return new(mib,container,c.Volume.Uuid,c.Volume.Name,root.Created,entries,Read);}
            catch(InvalidDataException ex){throw new InvalidDataException(SourceFormat,ex);}
        }
        using var image=Rebuild();
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var bytes=new byte[MiB];
        for(long at=0;at<image.Length;at+=MiB)
        {
            cancel.ThrowIfCancellationRequested();
            image.Read(at,bytes);
            digest.AppendData(bytes);
        }
        Need(Convert.ToHexString(digest.GetHashAndReset()).Equals(expected,StringComparison.OrdinalIgnoreCase),
            SourceFormat);
    }

    static bool Same(WorkspaceContent a,WorkspaceContent b)
    {
        if(a with {Data=null}!=b with {Data=null})return false;
        if(a.Data==null || b.Data==null)return a.Data==b.Data;
        return a.Data.Length==b.Data.Length && a.Data.SourceLimit==b.Data.SourceLimit &&
            a.Data.Blocks.SequenceEqual(b.Data.Blocks);
    }

    static void Compare(WorkspaceTree tree,WorkspaceTree saved,CancellationToken cancel)
    {
        var queue=new Queue<(Node Live,Node Saved)>();
        queue.Enqueue((tree.Root,saved.Root));
        while(queue.TryDequeue(out var row))
        {
            cancel.ThrowIfCancellationRequested();
            var (a,b)=row;
            Need(a.Key==b.Key && a.Key==a.Info.Key && a.Parent?.Key==b.Parent?.Key && a.Name==b.Name &&
                a.Folder==b.Folder && a.Children?.Count==b.Children?.Count && !a.DeletePending &&
                a.Body.Deleting==0 && a.Body.Links==1 && b.Body.Links==1 && a.Body.Source==b.Body.Source &&
                (b.Body.Source==null)==(b.Key>=WorkspaceTree.FirstNew) && Same(a.Info,b.Info),
                "与工作区的最新提交不一致，或仍在等待删除。请关闭占用该项目的程序，正常卸载后重试。",a.Name);
            if(b.Children==null)continue;
            for(int i=0;i<b.Children.Count;i++)
            {
                var child=a.Children!.Values[i];
                Need(child.Parent==a && a.Children.Keys[i]==child.Name,"的上级目录或名称不一致。"+Keep,child.Name);
                queue.Enqueue((child,b.Children.Values[i]));
            }
        }
    }

    static ulong Nanoseconds(ulong time,InodeTime? original,string? name=null,string field="当前时间")
    {
        // FILETIME rounds down by up to 99 ns. Keep the untouched remainder.
        if(original is {} old && old.Utc is {} date && (ulong)date.ToFileTimeUtc()==time)return old.Word;
        ulong epoch=(ulong)DateTime.UnixEpoch.ToFileTimeUtc();
        if(time<=epoch || time-epoch>long.MaxValue/100)
            throw new InvalidDataException((name==null?"":Shown(name)+"的")+field+
                "超出可保存范围。请核对时间，须晚于 1970-01-01 00:00:00，最晚为 2262-04-11 23:47:16.8547757（UTC）。");
        return (time-epoch)*100;
    }

    static void CheckAttributes(Node node)
    {
        uint flags=node.Info.Attributes;
        if(BlankVolumeAdmission.Supported(flags,node.Folder,node.Parent!=null))return;
        var names=new List<string>();
        if((flags&1)!=0)names.Add("只读");
        if((flags&WorkspaceTree.Hidden)!=0)names.Add("隐藏");
        if((flags&4)!=0)names.Add("系统");
        if((flags&0x100)!=0)names.Add("临时");
        if((flags&0x2000)!=0)names.Add("不索引内容");
        string text=names.Count==0?$"0x{flags:X}":string.Join("、",names);
        throw new InvalidDataException($"{Shown(node.Name)}的 Windows 属性（{text}）无法原样保存。"+
            "如需保留这些属性，请继续使用原镜像和工作区。若确认可以取消，请在工作区中调整属性后重试。");
    }

    static List<FreshItem> Plan(WorkspaceTree tree,WorkspaceTree saved,
        Dictionary<ulong,Node> files,CancellationToken cancel)
    {
        Compare(tree,saved,cancel);
        var result=new List<FreshItem>();
        var folders=new Queue<(Node Folder,ulong Id)>();
        folders.Enqueue((saved.Root,2));
        while(folders.TryDequeue(out var row))
        {
            cancel.ThrowIfCancellationRequested();
            // Hidden maps to UF_HIDDEN. ReadOnly files use mode 0444.
            // Directory and Archive are Windows presentation bits.
            CheckAttributes(row.Folder);
            foreach(var n in row.Folder.Children!.Values)
            {
                cancel.ThrowIfCancellationRequested();
                Need(result.Count<100_000,"文件和文件夹合计超过 10 万项。请保留原镜像和工作区，分批复制到多个卷。");
                Component(n.Name);
                ulong id=(ulong)result.Count+16;
                var i=n.Info;
                if(n.Folder)folders.Enqueue((n,id));
                else
                {
                    CheckAttributes(n);
                    files.Add(id,n);
                }
                var old=n.Body.Source?.Inode;
                result.Add(new(id,row.Id,n.Name,n.Folder,n.Length,
                    Nanoseconds(i.Creation,old?.Created,n.Name,"创建时间"),Nanoseconds(i.Write,old?.Modified,n.Name,"修改时间"),
                    Nanoseconds(i.Change,old?.Changed,n.Name,"属性更改时间"),Nanoseconds(i.Access,old?.Accessed,n.Name,"访问时间"),
                    (i.Attributes&WorkspaceTree.Hidden)!=0,(i.Attributes&WorkspaceTree.ReadOnly)!=0,
                    i.Attributes&WindowsFileHints.Mask));
            }
        }
        return result;
    }

    static void CheckOutput(FreshImage result,WorkspaceTree tree,List<FreshItem> items,
        Dictionary<ulong,Node> files,ulong stamp,CancellationToken cancel)
    {
        var view=new Container(result).OpenBest(cancel);
        var c=view.Read(view.Volumes.Single(),cancel);
        var review=view.CheckSpace(c,cancel);
        Healthy(c);
        Need(review.CountedFreeBytes==result.Length-result.UsedBytes,"新镜像的可用空间与计划不符。"+Keep);
        CheckContents(c,tree,items,files,stamp,cancel);
    }

    // Validate the actual archived tree again through the sealed file handle.
    // The names, times and contents must agree with the opened workspace.
    static void CheckContents(Catalog c,WorkspaceTree tree,List<FreshItem> items,
        Dictionary<ulong,Node> files,ulong stamp,CancellationToken cancel)
    {
        Need(c.Volume.Name==tree.Catalog.Volume.Name &&
            Describe(c.Root)==new FreshItem(2,1,"",true,0,stamp,stamp,stamp,stamp),"新镜像的卷名或根目录核对失败。"+Keep);

        var expected=new byte[65536];
        var actual=new byte[65536];
        int index=0;
        foreach(var entry in c.Root.Descendants())
        {
            cancel.ThrowIfCancellationRequested();
            Need(index<items.Count && Describe(entry,c)==items[index++],"的目录记录或时间与另存计划不一致。"+Keep,entry.Name);
            if(entry.IsFolder)continue;
            var live=tree.Find(entry.Path);
            Need(live?.Key==files[entry.ObjectId].Key,"的路径与工作区不一致。请检查路径长度和文件名。",entry.Name);
            for(long at=0;at<entry.Length;at+=expected.Length)
            {
                cancel.ThrowIfCancellationRequested();
                int n=(int)Math.Min(expected.Length,entry.Length-at);
                c.Read(entry,at,actual.AsSpan(0,n));
                Need(tree.Read(live!,at,expected.AsSpan(0,n))==n &&
                    actual.AsSpan(0,n).SequenceEqual(expected.AsSpan(0,n)),"的文件内容与工作区不一致。"+Keep,entry.Name);
            }
        }
        Need(index==items.Count,"新镜像中的目录项不完整。"+Keep);
        c.Verify(true,cancel);
    }
}

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Apfs.Core;

namespace Apfs.Reader;

public sealed partial class Session
{
    // 绑定已打开的镜像和实际 Windows 投影，不绑定主机文件名或盘符。
    // 调用方先核对当前目录的分配位图。只读占位项也参与编号，不能赋予其文件写权限。
    internal string WorkspaceIdentity(CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        WorkspaceIdentityCore(null,cancel,progress);

    // Only the guarded physical worker supplies a live, authenticated lease.
    // Keep the standard image-only maintenance and projection APIs closed.
    internal string IndexedWorkspaceIdentity(IndexedPartition lease,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)=>WorkspaceIdentityCore(
            lease??throw new ArgumentNullException(nameof(lease)),cancel,progress);

    string WorkspaceIdentityCore(IndexedPartition? lease,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        lock(gate)
        {
            cancel.ThrowIfCancellationRequested();
            if(lease!=null && !ReferenceEquals(lease,indexed))
                throw new InvalidOperationException("工作区分区索引不属于当前会话。");
            if(lease==null && source is not ImageSource)
                throw new NotSupportedException("本地工作区仅适用于单个平面镜像文件，不支持设备、DMG、稀疏包或分段镜像。");
            EnsureCanChange();
            if(Active is not {} view || Catalog is not {} tree)
                throw new InvalidOperationException("请先选择镜像分区并读取当前卷目录。");
            CheckIdentity(view.Partition,view.Container);
            CheckIndexedSelection(view,tree.Volume,tree.Snapshot);
            var selection=view.Selection;
            if(tree.Historical || selection.Historical || tree.Snapshot!=null)
                throw new InvalidOperationException("历史检查点或快照不能用作本地工作区的来源。");
            if(!ReferenceEquals(view.Session,this) || !Layout.Any(p=>ReferenceEquals(p,view.Partition)) ||
                !ReferenceEquals(selection.Space,tree.Space) ||
                !ReferenceEquals(RequireSameVolume(selection.Volumes,tree.Volume),tree.Volume))
                throw new InvalidDataException("工作区镜像分区、检查点或卷的对应关系不明确。");
            if(tree.IndexProtection!=null || tree.Allocations.Conflicts!=0)
                throw new InvalidDataException("文件区段与索引或归属记录存在冲突，不能建立工作区。");
            if(tree.Stats.PathsToReview!=0 || tree.Stats.DifferentLinkCounts!=0)
                throw new InvalidDataException("目录名称、对象身份或硬链接数量不明确，不能建立工作区。");
            if(tree.Log.Partial || tree.Stats.FoldersWithGaps!=0 || tree.Stats.UnreachableFiles!=0)
                throw new InvalidDataException("目录存在缺失或未解决的读取问题，不能建立工作区。");
            var state=tree.Access.State;
            if(tree.SpaceReview is not {} review)
                throw new InvalidOperationException("请先完成当前检查点的空间分配核对。");
            if(!review.Consistent || review.Checkpoint!=selection.Checkpoint.Xid || !tree.VolumeSpace.Consistent)
                throw new InvalidDataException("当前检查点的空间分配核对未通过，不能建立工作区。");

            ulong before=revision;
            void Current()
            {
                cancel.ThrowIfCancellationRequested();
                EnsureCanChange();
                if(!ReferenceEquals(Active,view) || !ReferenceEquals(Catalog,tree) ||
                    !ReferenceEquals(state,tree.Access.State) || revision!=before)
                    throw new InvalidOperationException("绑定期间目录或读取条件发生变化，请重新核对。");
                tree.Verify(true,cancel);
            }

            Current();
            if(lease!=null)
            {
                lease.Revalidate(cancel);
                Current();
                string bound=HashWorkspaceView(view,tree,lease.Source.Sha256,lease.Source.Length,lease,cancel,progress);
                Current();
                lease.Revalidate(cancel);
                Current();
                return bound;
            }
            var prior=ImageCheck;
            // CheckImage 重新读取已持有的 ImageSource 全部原始字节，包括分区外和未使用区域。
            // 它在扫描两侧检查文件标识和状态，并沿用会话的 I/O 故障锁。
            var image=CheckImage(cancel,progress);
            Current();
            if(prior!=null && !tree.ConfirmReads(prior.StoredSha256,image.StoredSha256))
                throw new IOException(tree.Failure);
            string identity=HashWorkspaceView(view,tree,image.StoredSha256,image.StoredBytes,null,cancel,progress);
            Current();
            return identity;
        }
    }

    static string HashWorkspaceView(View view,Catalog tree,string sha256,long bytes,IndexedPartition? lease,
        CancellationToken cancel,IProgress<ScanProgress>? progress)=>
        HashWorkspaceView(view.Partition,view.Container,view.Selection.Checkpoint,tree,sha256,bytes,lease,cancel,progress);

    internal static string FlatWorkspaceIdentity(Partition part,Container container,Catalog tree,
        string sha256,CancellationToken cancel)
    {
        if(part.Start!=0 || part.Length!=container.Capacity || part.Id!=Guid.Empty || part.SectorSize!=0 ||
            container.Latest.Xid!=tree.Volume.Xid || tree.Historical || tree.Snapshot!=null)
            throw new InvalidDataException("Expected the current volume in a single flat APFS image.");
        return HashWorkspaceView(part,container,container.Latest,tree,sha256,part.Length,null,cancel,null);
    }

    static string HashWorkspaceView(Partition part,Container container,Checkpoint point,Catalog tree,string sha256,
        long bytes,IndexedPartition? lease,CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Number(ulong value)
        {
            Span<byte> bytes=stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes,value);
            hash.AppendData(bytes);
        }
        void Name(string name)
        {
            Number((ulong)name.Length);
            hash.AppendData(MemoryMarshal.AsBytes(name.AsSpan())); // Windows x64，精确的 UTF-16LE 代码单元。
        }

        if(lease==null)hash.AppendData("APFS-WORKSPACE-VIEW-1\0"u8);
        else
        {
            hash.AppendData("APFS-WORKSPACE-PHYSICAL-1\0"u8);
            hash.AppendData(Convert.FromHexString(lease.Binding.Fingerprint));
            hash.AppendData(Convert.FromHexString(lease.Source.IndexSha256!));
        }
        hash.AppendData(Convert.FromHexString(sha256));
        Number((ulong)bytes);
        hash.AppendData(part.Id.ToByteArray(true));
        Number((ulong)part.Start);Number((ulong)part.Length);Number((ulong)part.SectorSize);
        hash.AppendData(container.Uuid.ToByteArray(true));
        Number((ulong)container.BlockSize);Number((ulong)container.Capacity);
        Number(point.Xid);Number((ulong)point.Block);Number((ulong)point.ObjectMap);
        var volume=tree.Volume;
        hash.AppendData(volume.Uuid.ToByteArray(true));
        Number(volume.Id);Number(volume.Xid);Number((ulong)volume.Block);Number(volume.RootId);
        Number(volume.Incompatible);Number(volume.Flags);

        const string step="核对本地工作区目录映射";
        var pending=new Queue<(Entry Folder,ulong Key)>();
        var directories=new HashSet<ulong>();
        ulong count=0;
        int files=0;
        void Emit(Entry entry,ulong parent)
        {
            if((count&2047)==0)
            {
                progress?.Report(new(step,(long)count));
                cancel.ThrowIfCancellationRequested();
            }
            if(entry.ObjectId==0 || entry.NeedsNameReview || entry.LinkCountDiffers ||
                entry.MissingBranches!=0 || entry.Length<0 ||
                entry.Allocation is AllocationCheck.Conflict or AllocationCheck.IndexOverlap ||
                entry.Attributes.Any(a=>a.Allocation is AllocationCheck.Conflict or AllocationCheck.IndexOverlap))
                throw new InvalidDataException("目录项身份、链接或区段分配存在冲突，不能建立工作区。");
            ulong key=++count;
            switch(entry.Kind)
            {
                case EntryKind.Folder when entry.Problem==null && directories.Add(entry.ObjectId):
                    pending.Enqueue((entry,key));
                    break;
                case EntryKind.File when entry.Readable:
                    files++;
                    break;
                case EntryKind.SymbolicLink:
                case EntryKind.Special:
                    break;
                case EntryKind.File:
                    throw new InvalidDataException("普通文件不可读取，不能建立工作区。"+entry.Problem);
                default:throw new InvalidDataException("目录含有缺失、重复或无法识别的项目。");
            }
            Number(key);Number(parent);
            Name(entry.Name);Name(entry.OriginalName);
            Number(entry.ObjectId);Number((ulong)entry.Kind);Number((ulong)entry.Length);
            Number(entry.Readable?1UL:0);Number((ulong)entry.VisibleNames);
        }

        if(tree.Root.Parent!=null || !tree.Root.IsFolder)throw new InvalidDataException("工作区根目录无效。");
        Emit(tree.Root,0); // 根为 1，不能按名称、对象号或深度优先重排。
        while(pending.TryDequeue(out var parent))
        {
            cancel.ThrowIfCancellationRequested();
            if(parent.Folder.Children.Count==0)continue;
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var entry in parent.Folder.Children)
            {
                WindowsInput.CheckPart(entry.Name);
                if(!ReferenceEquals(entry.Parent,parent.Folder) || !names.Add(entry.Name) || WindowsNames.HasDisplayControl(entry.Name))
                    throw new InvalidDataException("Windows 目录映射的父项或名称不唯一。");
                Emit(entry,parent.Key);
            }
        }
        if(files!=tree.Stats.VisibleFiles || directories.Count-1!=tree.Stats.Folders)
            throw new InvalidDataException("工作区目录映射与目录统计不一致。");
        Number(count);
        progress?.Report(new(step,(long)count,(long)count));
        cancel.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

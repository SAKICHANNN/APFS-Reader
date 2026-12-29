using Apfs.Core;

namespace Apfs.Mount;

internal sealed record WorkspaceRepackResult(long SourceBytes,long TargetBytes,long Generation,
    int Blocks,long PayloadBytes,long RecoveredTailBytes);

internal sealed partial class WorkspaceTree
{
    // 走和挂载相同的重放与目录校验。只保留修订记录，允许先释放整棵合并目录树。
    internal static WorkspaceManifest RepackSnapshot(Catalog catalog,WorkspaceLog log,CancellationToken cancel,
        Action<WorkspaceTree,WorkspaceManifest>? inspect=null)
    {
        var tree=new WorkspaceTree(catalog,log,()=>0,cancel);
        var manifest=new WorkspaceManifest(tree.next,tree.names.Values.ToArray(),tree.contents.Values.ToArray());
        inspect?.Invoke(tree,manifest);
        return manifest;
    }
}

// 离线另存。调用方持有同一镜像及两个独占日志，目标由 CreateNew 创建。
// 输出仍须配合原镜像使用。失败时目标可能已有完整封签，只有方法成功返回才表示已回读验证。
internal static class WorkspaceRepack
{
    internal static WorkspaceRepackResult Copy(Catalog catalog,WorkspaceLog source,WorkspaceLog target,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        if(ReferenceEquals(source,target) || !source.SameSource(target))
            throw new InvalidDataException("工作区另存需要两个独立文件，且必须绑定同一原始镜像。");
        long generation=source.Generation,original=source.FileBytes;
        if(generation==0 || source.RecoveredTailBytes!=0)
            throw new InvalidDataException("工作区没有已提交的清单或存在未提交的尾部，无法压实。");
        long written=target.FileBytes,committed=0;
        if(target.Generation!=0 || target.RecoveredTailBytes!=0 || written!=4096)
            throw new InvalidDataException("压实目标必须是全新的空工作区。");
        var review=catalog.SpaceReview;
        void Check()
        {
            cancel.ThrowIfCancellationRequested();
            if(source.Faulted || target.Faulted || source.Generation!=generation || source.FileBytes!=original ||
                target.Generation!=committed || target.FileBytes!=written)
                throw new IOException("压实期间工作区已改变或停止读写。");
            if(catalog.Faulted || catalog.NeedsAttention || catalog.Snapshot!=null ||
                !ReferenceEquals(review,catalog.SpaceReview))
                throw new IOException("压实期间原镜像或分配检查结果已改变。");
        }
        void Report(string step,int count=0,int? total=null)
        {
            Check();
            progress?.Report(new(step,count,total));
            Check();
        }

        Report("核对工作区与原镜像");
        source.VerifyCommitted(cancel);
        target.VerifyCommitted(cancel);
        int blocks=0;
        long bytes=0;
        var buffer=new byte[65536];
        byte[] Relocate()
        {
            var manifest=WorkspaceTree.RepackSnapshot(catalog,source,cancel);
            blocks=manifest.Contents.Sum(item=>item.Data?.BlockCount??0);
            int completed=0;
            const string copying="压实当前工作区数据块";
            Report(copying,0,blocks);
            for(int i=0;i<manifest.Contents.Length;i++)
            {
                cancel.ThrowIfCancellationRequested();
                var item=manifest.Contents[i];
                if(item.Data is not {BlockCount:>0} data)continue;
                // Blocks 是当前文件的独立副本。仅替换物理位置，保留逻辑页号、洞和继承上界。
                var pages=data.Blocks;
                foreach(long number in pages.Keys.ToArray())
                {
                    Check();
                    var old=pages[number];
                    var payload=buffer.AsSpan(0,old.Length);
                    source.Read(old,payload);
                    cancel.ThrowIfCancellationRequested();
                    var relocated=target.Append(payload);
                    if(relocated.Offset!=written || relocated.Length!=old.Length || relocated.Sha256!=old.Sha256)
                        throw new InvalidDataException("压实后的工作区数据块与原记录不符。");
                    written=target.FileBytes;
                    bytes+=old.Length;
                    pages[number]=relocated;
                    completed++;
                    if(completed==1 || completed==blocks || completed%128==0)Report(copying,completed,blocks);
                }
                manifest.Contents[i]=item with
                {
                    Data=WorkspaceData.FromPages(data.Length,data.SourceLimit,pages,data.BlockCount>WorkspaceData.MaxBlocks)
                };
            }

            Report("写入压实清单");
            return manifest.Encode();
        }

        try
        {
            // 只保留编码结果，避免回读时再持有源清单的全部文件与页表。
            byte[] expected=Relocate();
            catalog.Verify(true,cancel);
            Check();
            target.Commit(expected);
            committed=1;
            written=target.FileBytes;

            const string reading="回读压实工作区";
            Report(reading,0,blocks);
            target.VerifyCommitted(cancel);
            if(!expected.AsSpan().SequenceEqual(target.Metadata))
                throw new InvalidDataException("压实后的工作区清单与写入前不符。");
            // 从已与物理日志逐字节核对过的提交重放，不信任复制期间的页表。
            var replay=WorkspaceTree.RepackSnapshot(catalog,target,cancel);
            int completed=0;
            foreach(var item in replay.Contents)
            {
                cancel.ThrowIfCancellationRequested();
                if(item.Data is not {BlockCount:>0} data)continue;
                foreach(var chunk in data.Blocks.Values)
                {
                    Check();
                    target.Read(chunk,buffer.AsSpan(0,chunk.Length));
                    completed++;
                    if(completed==1 || completed==blocks || completed%128==0)Report(reading,completed,blocks);
                }
            }
            if(completed!=blocks)throw new InvalidDataException("回读的工作区数据块数量不符。");
            source.VerifyCommitted(cancel);
            target.VerifyCommitted(cancel);
            catalog.Verify(true,cancel);
            Check();
            return new(original,written,generation,blocks,bytes,source.RecoveredTailBytes);
        }
        finally{Array.Clear(buffer);}
    }
}

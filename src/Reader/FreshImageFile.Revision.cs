using System.Security.Cryptography;
using Apfs.Core;

namespace Apfs.Reader;

internal sealed record ImagePage(int Block,string BeforeSha256,ReadOnlyMemory<byte> After);
internal sealed record ImageBatch(IReadOnlyList<ImagePage> Pages);

internal sealed partial class FreshImageFile
{
    const int PageBytes=4096;
    const int MiB=1<<20;

    // 只有创建时才能选择修订。没有从路径、句柄或其他 FreshImageFile 接管文件的分支。
    internal static FreshImageFile CreateRevisable(string target,long bytes)
    {
        if(bytes is not (4*MiB or 16*MiB or 64*MiB or 128*MiB))
            throw new ArgumentOutOfRangeException(nameof(bytes));
        return new(target,bytes,true);
    }

    static void CheckRevision(bool ok)
    {
        if(!ok)throw new InvalidDataException("新镜像修订计划、原页或完整镜像摘要不符，不能发布。");
    }
    static bool ValidDigest(string value)=>value is {Length:64} && value.All(char.IsAsciiHexDigit);
    static bool Matches(string expected,ReadOnlySpan<byte> digest)=>
        expected.Equals(Convert.ToHexString(digest),StringComparison.OrdinalIgnoreCase);
    static void CheckPage(ImagePage page,ReadOnlySpan<byte> before)=>
        CheckRevision(Matches(page.BeforeSha256,SHA256.HashData(before)) && !before.SequenceEqual(page.After.Span));

    // Count、索引器和 MemoryManager 都可能执行调用方代码。先在锁外复制，
    // 每块最多一份，后续所有检查和写入只访问这些私有副本。
    sealed record Frozen(ImagePage[][] Batches,ImagePage?[] ByBlock);
    Frozen Freeze(IReadOnlyList<ImageBatch> ordered,CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(ordered);
        int blocks=checked((int)(length/PageBytes)),count=ordered.Count;
        CheckRevision(count>0 && count<=blocks);
        var batches=new ImagePage[count][];
        var index=new ImagePage?[blocks];
        int remaining=blocks;
        for(int i=0;i<count;i++)
        {
            cancel.ThrowIfCancellationRequested();
            var pages=ordered[i]?.Pages??throw new InvalidDataException("缺少镜像页批次。");
            int n=pages.Count;
            CheckRevision(n>=0 && n<=remaining);
            remaining-=n;
            var batch=batches[i]=new ImagePage[n];
            int last=-1;
            for(int j=0;j<n;j++)
            {
                cancel.ThrowIfCancellationRequested();
                var p=pages[j]??throw new InvalidDataException("缺少镜像页。");
                CheckRevision(p.Block>last && p.Block<blocks && index[p.Block]==null &&
                    ValidDigest(p.BeforeSha256) && p.After.Length==PageBytes);
                batch[j]=index[p.Block]=new(p.Block,p.BeforeSha256,p.After.Span.ToArray());
                last=p.Block;
            }
        }
        CheckRevision(remaining<blocks);
        return new(batches,index);
    }

    // 写前同时核对完整原图和在内存中预演的完整后图。写后再从头读取实际文件。
    void CheckWhole(string expected,CancellationToken cancel,Frozen? plan=null,string? after=null)
    {
        CheckStage();
        var file=guard.Stream;
        file.Position=Position(0,0);
        using var actual=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var trial=plan==null?null:IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer=new byte[MiB];
        for(long offset=0;offset<length;offset+=MiB)
        {
            cancel.ThrowIfCancellationRequested();
            file.ReadExactly(buffer);
            actual.AppendData(buffer);
            if(plan==null)continue;
            for(int at=0;at<MiB;at+=PageBytes)
            {
                if(plan.ByBlock[(offset+at)/PageBytes] is not {} page)continue;
                var slice=buffer.AsSpan(at,PageBytes);
                CheckPage(page,slice);
                page.After.Span.CopyTo(slice);
            }
            trial!.AppendData(buffer);
        }
        CheckRevision(Matches(expected,actual.GetHashAndReset()) &&
            (trial==null || Matches(after!,trial.GetHashAndReset())));
        CheckStage();
        cancel.ThrowIfCancellationRequested();
    }

    void Apply(Frozen plan,CancellationToken cancel)
    {
        var file=guard.Stream;
        var buffer=new byte[PageBytes];
        foreach(var batch in plan.Batches)
        {
            cancel.ThrowIfCancellationRequested();
            CheckStage();
            foreach(var page in batch)
            {
                cancel.ThrowIfCancellationRequested();
                file.Position=Position((long)page.Block*PageBytes,PageBytes);
                file.ReadExactly(buffer);
                CheckPage(page,buffer);
                file.Position=Position((long)page.Block*PageBytes,PageBytes);
                file.Write(page.After.Span);
            }
            file.Flush(true); // 空批同样保留有序屏障
            CheckStage();
            foreach(var page in batch)
            {
                cancel.ThrowIfCancellationRequested();
                file.Position=Position((long)page.Block*PageBytes,PageBytes);
                file.ReadExactly(buffer);
                CheckRevision(buffer.AsSpan().SequenceEqual(page.After.Span));
            }
        }
    }

    // 只负责有序写及物理字节校验。调用方仍须验证 APFS 语义后才可显式提交。
    internal ISource Revise(string expectedBefore,string expectedAfter,IReadOnlyList<ImageBatch> ordered,
        CancellationToken cancel=default)
    {
        lock(gate)
        {
            try
            {
                Require(Stage.Sealed);
                if(!revisable || !inspected || diskSha256!=null)throw new InvalidOperationException("只有已核对的可修订新镜像才能继续。");
                cancel.ThrowIfCancellationRequested();
                CheckRevision(ValidDigest(expectedBefore) && ValidDigest(expectedAfter) &&
                    expectedBefore.Equals(hash,StringComparison.OrdinalIgnoreCase));
                stage=Stage.Revising;
                inspected=false;
                current=null;
                hash=null;
            }
            catch{Fail();throw;}
        }
        try
        {
            var plan=Freeze(ordered,cancel);
            lock(gate)
            {
                Require(Stage.Revising); // 复制期间的重入、旧读视图访问或关闭均使本轮失效
                cancel.ThrowIfCancellationRequested();
                CheckWhole(expectedBefore,cancel,plan,expectedAfter);
                Apply(plan,cancel);
                CheckWhole(expectedAfter,cancel);
                hash=expectedAfter.ToUpperInvariant();
                stage=Stage.Sealed;
                return current=new Reader(this);
            }
        }
        catch{lock(gate)Fail();throw;}
    }
}

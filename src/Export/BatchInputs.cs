using System.Buffers;
using System.Security.Cryptography;
using Apfs.Core;
namespace Apfs.Export;

public sealed record PreviousBatch(string Folder,string? Expected=null);
public sealed record BatchMatch(int Number,string Receipt,bool Pinned,bool Completed,int Files,int Attributes,
    int Folders,long Bytes,int ArchiveIssues,int SourceDifferences,int UnusedDuplicates,int ConflictingRecords)
{
    // Observed in this whole receipt, not necessarily among the chosen matches.
    public int IdentityWarnings {get;init;}
    // The earlier job's own history. Never count it as a new observation.
    public int ReceiptFormat {get;init;}
    public int? PriorWarnings {get;init;}=0;
    public bool PriorWarningsUnknown=>ReceiptFormat==4;
    public int PreviousDifferences {get;init;}
    public int PriorIdentityWarnings {get;init;}
    public bool InheritedHistoryNeedsReview {get;init;}
    public bool HistoryNeedsReview=>InheritedHistoryNeedsReview || PriorWarningsUnknown || PriorWarnings>0 ||
        PreviousDifferences>0 || PriorIdentityWarnings>0;
}

internal sealed record BatchIdentity(string Folder,FileKey Root,LocalStamp Journal,string Digest)
{
    internal List<StoredObservation> Used {get;}=[];
}
internal sealed record BatchGuard(IReadOnlyList<BatchIdentity> Inputs,Restrictions? Policy)
{
    internal void Check(Catalog catalog)
    {
        if(catalog.Faulted || !ReferenceEquals(Policy,catalog.Access.State))
            throw new VerifiedCopy.Mismatch("核对后来源或读取限制发生变化，请重新核对旧批次。");
    }
    internal void RequireOutside(string destination)
    {
        string target=Path.TrimEndingDirectorySeparator(WindowsNames.FullLocalPath(destination));
        foreach(var old in Inputs)
        {
            string prefix=Path.EndsInDirectorySeparator(old.Folder)?old.Folder:old.Folder+"\\";
            if(target.Equals(old.Folder,StringComparison.OrdinalIgnoreCase) ||
               target.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))
                throw new IOException("请在全部旧批次之外选择补拷位置。旧副本和记录将原样保留。");
        }
    }
}

// Pins the actual selected directories and their journals. Never follows links
// from a receipt, including previousReceipts. Nothing here opens a write handle.
internal sealed partial class BatchInputs:IDisposable
{
    readonly List<(OutputDirectory dir,FileStream journal)> pins=[];
    readonly HashSet<FileKey> roots=[];
    (OutputDirectory,FileStream,FileKey) Open(string folder,int? disk,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var dir=OutputDirectory.ForLocal(folder,disk,cancel);
        try
        {
            var root=dir.LocalRoot;
            if(!roots.Add(root))throw new ArgumentException("同一批次文件夹不能选择两次。");
            var journal=dir.ReadFile("核对记录.jsonl");
            pins.Add((dir,journal));
            return (dir,journal,root);
        }
        catch{dir.Dispose();throw;}
    }
    internal sealed class Loaded(OutputDirectory dir,AuditReceipt receipt,BatchIdentity identity,int index,bool pinned)
    {
        internal readonly OutputDirectory Dir=dir;
        internal readonly BatchIdentity Identity=identity;
        internal readonly int Index=index;
        internal readonly Dictionary<string,AuditPart> Records=receipt.Parts.ToDictionary(x=>x.Path,StringComparer.Ordinal);
        internal int Files,Attributes,Folders,ArchiveIssues,SourceDifferences,UnusedDuplicates,ConflictingRecords;
        internal long Bytes;
        readonly bool completed=receipt.Complete;
        readonly int identityWarnings=receipt.IdentityWarnings;
        readonly int format=receipt.Format;
        readonly int? priorWarnings=receipt.PriorWarnings;
        readonly int previousDifferences=receipt.PreviousDifferences;
        readonly int priorNames=receipt.PriorIdentityWarnings;
        readonly bool inheritedHistory=receipt.InheritedHistoryNeedsReview;
        internal BatchMatch Result()=>new(Index,Identity.Digest,pinned,completed,Files,Attributes,Folders,Bytes,
            ArchiveIssues,SourceDifferences,UnusedDuplicates,ConflictingRecords)
            {IdentityWarnings=identityWarnings,ReceiptFormat=format,PriorWarnings=priorWarnings,
                PreviousDifferences=previousDifferences,PriorIdentityWarnings=priorNames,InheritedHistoryNeedsReview=inheritedHistory};
    }
    internal List<Loaded> Load(IReadOnlyList<PreviousBatch> batches,CopyPlan plan,IProgress<ScanProgress>? progress,
        CancellationToken cancel)
    {
        var allowance=new AuditReceipt.Allowance();
        var hashes=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result=new List<Loaded>(batches.Count);
        var catalog=plan.Catalog;
        foreach(var batch in batches)
        {
            int number=result.Count+1;
            progress?.Report(new ScanProgress($"检查第 {number} / {batches.Count} 批记录",0,0));
            var (dir,journal,root)=Open(batch.Folder,plan.PhysicalSource,cancel);
            var stamp=OutputDirectory.CheckStream(journal);
            var receipt=AuditReceipt.Read(journal,cancel,true,allowance);
            if(receipt.IndependentManifest!=null)
                throw new InvalidDataException($"第 {number} 批是独立核对记录，不能用于跳过正常目录中的文件。");
            if(batch.Expected!=null && !receipt.Hash.Equals(batch.Expected,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"第 {number} 批核对记录与提供的 SHA-256 不符。");
            if(receipt.Volume!=catalog.Volume.Uuid || receipt.Xid!=catalog.Volume.Xid ||
               receipt.Snapshot!=catalog.Snapshot?.Name || receipt.Historical!=catalog.Historical)
                throw new InvalidDataException($"第 {number} 批与当前的卷、版本或快照不一致。请打开同一版本再核对。");
            if(!hashes.Add(receipt.Hash))
                throw new InvalidDataException($"第 {number} 批核对记录重复。相同记录的副本请分别复核。");
            if(OutputDirectory.CheckStream(journal)!=stamp)throw new IOException($"第 {number} 批记录在读取期间变化。");
            result.Add(new(dir,receipt,new(dir.Job,root,stamp,receipt.Hash),number,batch.Expected!=null));
        }
        return result;
    }

    // Review can end long before the user chooses a destination. Bind the
    // destination to those observed roots and re-check the entire ledger before
    // starting a fresh job. CheckUsed checks each accepted path separately.
    internal static BatchInputs? Hold(CopyPlan plan,OutputDirectory destination,CancellationToken cancel)
    {
        if(plan.Previous is not {} guard)return null;
        guard.Check(plan.Catalog);
        return Reopen(guard.Inputs,cancel,destination,plan.PhysicalSource);
    }

    internal static BatchInputs Reopen(IReadOnlyList<BatchIdentity> previous,CancellationToken cancel,
        OutputDirectory? destination=null,int? sourceDisk=null)
    {
        var inputs=new BatchInputs();
        var buffer=ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            foreach(var prior in previous)
            {
                destination?.ExcludeFolder(prior.Root);
                var (_,journal,key)=inputs.Open(prior.Folder,sourceDisk,cancel);
                if(key!=prior.Root || OutputDirectory.CheckStream(journal)!=prior.Journal)
                    throw new IOException("旧批次位置或记录已经变化。请重新核对。");
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int n;
                while((n=journal.Read(buffer,0,65536))!=0)
                {
                    cancel.ThrowIfCancellationRequested();
                    hash.AppendData(buffer,0,n);
                }
                if(Convert.ToHexStringLower(hash.GetHashAndReset())!=prior.Digest ||
                    OutputDirectory.CheckStream(journal)!=prior.Journal)
                    throw new IOException("旧记录与上次核对时的摘要不符，请重新核对。");
            }
            return inputs;
        }
        catch{inputs.Dispose();throw;}
        finally{ArrayPool<byte>.Shared.Return(buffer,true);}
    }
    public void Dispose()
    {
        foreach(var (dir,journal) in pins){journal.Dispose();dir.Dispose();}
        pins.Clear();
    }
}

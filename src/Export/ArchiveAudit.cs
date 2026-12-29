using System.Buffers;
using System.Security.Cryptography;
using Apfs.Core;
namespace Apfs.Export;

public sealed record AuditIssue(string Path,string Reason);
public sealed record AuditResult(string Folder,string ManifestSha256,bool Pinned,Guid Volume,ulong Xid,string? Snapshot,
    bool Historical,bool Partial,bool HasEnd,bool OriginalComplete,int Planned,int Recorded,
    int VerifiedFiles,int VerifiedAttributes,int VerifiedFolders,long VerifiedBytes,int Problems,
    IReadOnlyList<AuditIssue> Issues)
{
    public bool Matches=>Problems==0 && VerifiedFiles+VerifiedAttributes==Recorded;
    public bool Complete=>HasEnd && OriginalComplete && Matches;
    public string? PreviousReceipt {get; init;}
    public IReadOnlyList<string> PreviousReceipts {get;init;}=[];
    public int ReceiptFormat {get;init;}
    public bool InheritedHistoryNeedsReview {get;init;}
    public int? PriorWarnings {get;init;}=0;
    public bool PriorWarningsUnknown=>ReceiptFormat==4;
    public int IdentityWarnings {get;init;}
    public int PriorIdentityWarnings {get;init;}
    public string? IndependentManifest {get; init;}
    public int PreviousDifferences {get; init;}
}

/// Verifies only the files named by verified rows. No source disk or admin
/// privilege required. A trusted out-of-band receipt hash is optional.
public static class ArchiveAudit
{
    internal static LocalStamp CheckStoredPart(OutputDirectory dir,AuditPart item,byte[] buffer,Action<long> progress,
        CancellationToken cancel)
    {
        if(item.Folder){dir.Visit(item.Path);return dir.FolderStamp;}
        dir.Visit(Path.GetDirectoryName(item.Path)!);
        using var file=dir.ReadFile(Path.GetFileName(item.Path));
        var observed=OutputDirectory.CheckStream(file);
        if(file.Length!=item.Size)throw new InvalidDataException($"大小变化。记录 {item.Size:N0} 字节，实际 {file.Length:N0} 字节。");
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long n=0;
        while(n<item.Size)
        {
            cancel.ThrowIfCancellationRequested();
            int k=(int)Math.Min(buffer.Length,item.Size-n);
            file.ReadExactly(buffer,0,k);
            sha.AppendData(buffer,0,k);
            n+=k;
            progress(n);
        }
        string digest=Convert.ToHexStringLower(sha.GetHashAndReset());
        if(file.ReadByte()!=-1 || !digest.Equals(item.Digest,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("文件内容的 SHA-256 与复制记录不同。");
        if(OutputDirectory.CheckStream(file)!=observed)
            throw new IOException("核对过程中副本发生变化，请重新核对。");
        return observed;
    }

    public static AuditResult Run(string folder,string? expected=null,IProgress<ScanProgress>? progress=null,
        CancellationToken cancel=default,Action<AuditIssue>? onIssue=null)
    {
        cancel.ThrowIfCancellationRequested();
        if(expected!=null && (expected.Length!=64 || !expected.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("需要完整的核对记录 SHA-256。");
        using var dir=OutputDirectory.ForAudit(folder,cancel);
        using var journal=dir.ReadFile("核对记录.jsonl");
        var receipt=AuditReceipt.Read(journal,cancel);
        if(expected!=null && !receipt.Hash.Equals(expected,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("核对记录与提供的 SHA-256 不符，已停止。请先确认记录来源。");
        var issues=new List<AuditIssue>();
        int bad=0,files=0,attrs=0,folders=0,finished=0;
        long verified=0,walked=0,last=-1000;
        var buffer=ArrayPool<byte>.Shared.Rent(1024*1024);
        try
        {
            foreach(var item in receipt.Parts)
            {
                cancel.ThrowIfCancellationRequested();
                void Report(long offset)
                {
                    long t=Environment.TickCount64;
                    if(t-last<120)return;
                    last=t;
                    var label=$"复核副本  ·  {finished:N0} / {receipt.Parts.Count:N0}\n{item.Path}";
                    progress?.Report(receipt.Bytes>0?ScanProgress.Fraction(label,(double)(walked+offset)/receipt.Bytes):
                        new ScanProgress(label,finished,receipt.Parts.Count));
                }
                try
                {
                    Report(0);
                    CheckStoredPart(dir,item,buffer,Report,cancel);
                    if(item.Folder)folders++;
                    else if(item.Extra)attrs++;else files++;
                    verified+=item.Size;
                }
                catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    bad++;
                    var issue=new AuditIssue(item.Path,ex.Message);
                    if(issues.Count<100)issues.Add(issue);
                    onIssue?.Invoke(issue);
                }
                finally{finished++;walked+=item.Size;}
            }
        }
        finally{ArrayPool<byte>.Shared.Return(buffer,true);}
        cancel.ThrowIfCancellationRequested();
        return new(dir.Job,receipt.Hash,expected!=null,receipt.Volume,receipt.Xid,receipt.Snapshot,receipt.Historical,
            receipt.Partial,receipt.Finished,receipt.Complete,receipt.Planned,receipt.Entries,files,attrs,folders,verified,bad,
            issues.AsReadOnly()){PreviousReceipt=receipt.PreviousReceipt,PreviousDifferences=receipt.PreviousDifferences,
                PreviousReceipts=receipt.PreviousReceipts,ReceiptFormat=receipt.Format,PriorWarnings=receipt.PriorWarnings,
                InheritedHistoryNeedsReview=receipt.InheritedHistoryNeedsReview,
                IdentityWarnings=receipt.IdentityWarnings,PriorIdentityWarnings=receipt.PriorIdentityWarnings,
                IndependentManifest=receipt.IndependentManifest};
    }
}

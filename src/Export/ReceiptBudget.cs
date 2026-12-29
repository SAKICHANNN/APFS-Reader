using System.Text.Encodings.Web;
using System.Text.Json;

namespace Apfs.Export;

/// Enforce the same limits for writing, auditing and comparing before Begin creates anything.
/// Names have different lengths as APFS UTF-8, UTF-16 paths and escaped JSON text.
internal readonly record struct ReceiptBudget(int Lines,long PathChars,long SourceChars,long Bytes,
    long LongestLine,int LongestTarget)
{
    internal static readonly JavaScriptEncoder Encoder=JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
    // Includes fixed fields, largest integer/time formats, four digests, punctuation and LF.
    internal const int DataFields=640,FolderFields=96,FailureFields=384,FailureText=448;
    const int EndFields=1024,MaxErrorChars=4096;
    static int Encoded(string? text)=>text==null?0:JsonEncodedText.Encode(text,Encoder).EncodedUtf8Bytes.Length;
    internal void Check()
    {
        if(Lines>AuditReceipt.MaxLines || PathChars>AuditReceipt.MaxPaths || SourceChars>AuditReceipt.MaxSourceChars ||
            Bytes>AuditReceipt.MaxBytes)
            throw new IOException("本批文件或路径过多，无法生成可复核的完整记录。请分批选择。");
        if(LongestLine>AuditReceipt.MaxLine)
            throw new IOException("单项的原始路径或属性超过记录长度上限。请缩小选择范围。");
        if(LongestTarget>OutputDirectory.MaxPathChars)
            throw new IOException("目录过深，无法在本地安全保存。请另选项目。");
    }
    internal static ReceiptBudget Measure(CopyPlan plan,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        int rows=checked(2+plan.Items.Count+plan.ExtraCount);
        if(rows>AuditReceipt.MaxLines)
            throw new IOException("项目数量超过核对记录上限，请分批选择。");
        if(plan.Catalog.Volume.Uuid==Guid.Empty || plan.Catalog.Volume.Xid==0)
            throw new InvalidDataException("卷缺少可复核的身份信息。");
        long header=2048L+Encoded(plan.Catalog.Snapshot?.Name)+68L*(plan.Comparison?.Batches.Count??0);
        long footer=EndFields+6L*MaxErrorChars;
        long longest=Math.Max(header,footer),bytes=header+footer,paths=0,identity=0;
        int longestTarget=0;
        foreach(var part in plan.Parts)
        {
            cancel.ThrowIfCancellationRequested();
            var raw=VerifiedCopy.RawPath(part.Entry);
            var attr=part.Attribute?.Name;
            var relative=part.Relative;
            int prefix=part.Attribute==null?"文件\\".Length:"附加数据\\".Length;
            int destination=prefix+relative.Length;
            longestTarget=Math.Max(longestTarget,destination);
            if(part.Readable)
                longestTarget=Math.Max(longestTarget,prefix+relative.LastIndexOf('\\')+1+OutputFile.TemporaryNameLength);
            paths+=destination;
            identity+=raw.Length+(attr?.Length??0);
            long labels=(long)Encoded(raw)+Encoded(relative)+Encoded(attr);
            long fields=part.Folder?FolderFields:!part.Readable?DataFields+Encoded(part.Problem):
                Math.Max(DataFields+Encoded(part.Entry.IdentityNotice),FailureFields+FailureText);
            longest=Math.Max(longest,labels+Math.Max(fields,part.Readable?FailureFields+6L*MaxErrorChars:0));
            bytes+=labels+fields;
            if(paths>AuditReceipt.MaxPaths || identity>AuditReceipt.MaxSourceChars ||
                bytes>AuditReceipt.MaxBytes || longest>AuditReceipt.MaxLine)break;
        }
        var result=new ReceiptBudget(rows,paths,identity,bytes,longest,longestTarget);
        result.Check();
        return result;
    }

    static string Shorten(string text,int count)
    {
        const string note="…（信息过长，已截短）";
        int end=count-note.Length;
        if(char.IsHighSurrogate(text[end-1]))end--;
        return string.Concat(text.AsSpan(0,end),note);
    }
    internal static string? Summary(string? error)=>error?.Length>MaxErrorChars?Shorten(error,MaxErrorChars):error;
    internal static string Reason(string error,ref long reserve)
    {
        string reason=Summary(error)!;
        int additional=Math.Max(0,Encoded(reason)-FailureText);
        if(additional<=reserve)
        {
            reserve-=additional;
            return reason;
        }
        // At most six escaped bytes per UTF-16 unit. Keep the failure row even
        // if the batch is at the receipt limit and every file fails.
        return Shorten(reason,FailureText/6);
    }
}

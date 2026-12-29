using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Reader;

// 离线核对调用方已独占的日志。摘要覆盖文件原字节，包括旧修订、隔离区和页尾。
// 核对历史回滚需要外部保存的预期摘要。完整文件指纹不替代目录重放及活动数据块校验。
internal sealed record WorkspaceReceipt(string SourceId,long Generation,long Bytes,string Sha256)
{
    internal const string ProgressLabel="核对完整工作区日志 SHA-256";

    internal static WorkspaceReceipt Capture(WorkspaceLog log,FileStream stream,string sourceId,
        string? expected=null,CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        if(!log.Owns(stream))throw new InvalidOperationException("核对工作区时必须使用日志已持有的同一文件句柄。");
        if(log.Faulted || !stream.CanRead || !stream.CanSeek)throw new IOException("工作区日志已关闭或不可读。");
        string identity=log.SourceIdentity;
        if(sourceId is not {Length:64} || !sourceId.All(char.IsAsciiHexDigit) ||
            !identity.Equals(sourceId,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("工作区与当前镜像或卷身份不匹配。");
        if(expected!=null && (expected.Length!=64 || !expected.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("预期的工作区完整 SHA-256 必须是 64 位十六进制字符串。");
        if(log.RecoveredTailBytes!=0)
            throw new InvalidDataException($"工作区打开时有 {log.RecoveredTailBytes} 字节未提交尾部，请先核对并保留原件。");

        long generation=log.Generation,length=log.FileBytes,saved=stream.Position;
        void Current()
        {
            cancel.ThrowIfCancellationRequested();
            if(log.Faulted || log.Generation!=generation || log.FileBytes!=length || stream.Length!=length)
                throw new IOException("核对期间工作区日志已改变或停止读取。");
        }
        void Report(long count)
        {
            Current();
            progress?.Report(new(ProgressLabel,count,length));
            Current();
        }

        try
        {
            // VerifyCommitted 在同一句柄上重新校验版本、来源、提交链与当前快照，
            // 并拒绝本次打开以后追加但尚未提交的数据。
            log.VerifyCommitted(cancel);
            Report(0);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer=new byte[Math.Min(1<<20,length)];
            try
            {
                long at=0;
                while(at<length)
                {
                    Current();
                    // 进度回调可能通过只读视图改变文件位置。
                    stream.Position=at;
                    var part=buffer.AsSpan(0,(int)Math.Min(buffer.Length,length-at));
                    stream.ReadExactly(part);
                    hash.AppendData(part);
                    at+=part.Length;
                    if(at==length || at==buffer.Length || at%(16<<20)==0)Report(at);
                }
            }
            finally{Array.Clear(buffer);}
            log.VerifyCommitted(cancel);
            Current();
            string actual=Convert.ToHexString(hash.GetHashAndReset());
            if(expected!=null && !actual.Equals(expected,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("工作区完整日志 SHA-256 与预期不符，可能换用了其他副本或已回滚。");
            return new(identity,generation,length,actual);
        }
        finally{if(stream.CanSeek)stream.Position=saved;}
    }
}

using Apfs.Core;
using CopyLayout=Apfs.Reader.Transactions.ExistingVolume.CopyLayout;

namespace Apfs.Reader;

internal sealed partial class FreshImageFile
{
    readonly GptEnvelope? envelope;
    readonly NativeDiskLayout? layout;
    string? diskSha256;

    internal static FreshImageFile CreatePartition(string path,NativeDiskLayout plan)
    {
        plan.Check();
        return new(path,plan.PartitionBytes,true,disk:plan);
    }

    internal static FreshImageFile CreateDiskCopy(string path,NativeDiskLayout plan,CopyLayout copy)
    {
        ArgumentNullException.ThrowIfNull(copy);
        plan.CheckCopy();
        return new(path,plan.PartitionBytes,allocation:ImageAllocation.SparseCopy,disk:plan,copy:copy);
    }

    long StoredBytes=>layout?.DiskBytes??length;

    // All APFS offsets are partition-relative. Translate only after validating
    // the complete byte range, including zero-length requests at the boundary.
    long Position(long relative,int bytes)
    {
        Bounds.Require(length,relative,bytes);
        return checked((layout?.PartitionStart??0)+relative);
    }

    void CheckStage()
    {
        guard.VerifyStage();
        if(envelope==null)return;
        var stream=guard.Stream;
        long before=stream.Position;
        envelope.Verify(stream);
        stream.Position=before;
    }

    // Requested only after the final APFS check. Freeze the revision chain,
    // then repeat this read before the non-replacing publish.
    internal string FinalDiskDigest(CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        lock(gate)
        {
            try
            {
                Require(Stage.Sealed);
                if(envelope==null || !inspected || hash==null || chunkToken!=null && !chunksFinal)
                    throw new InvalidOperationException("请先核对 GPT 分区内的完整 APFS 卷。");
                cancel.ThrowIfCancellationRequested();
                guard.VerifyStage();
                // A synchronous reporter can reenter this lock. Reject a
                // nested read or publish even when it catches the exception.
                string label=diskSha256==null?"Checking the complete GPT image":"Rechecking the complete GPT image";
                stage=Stage.CheckingDisk;
                string result=envelope.Digest(guard.Stream,hash,cancel,(at,total)=>
                {
                    progress?.Report(new(label,at,total));
                    Require(Stage.CheckingDisk);
                });
                Require(Stage.CheckingDisk);
                guard.VerifyStage();
                cancel.ThrowIfCancellationRequested();
                CheckRevision(diskSha256==null || diskSha256==result);
                stage=Stage.Sealed;
                return diskSha256=result;
            }
            catch{Fail();throw;}
        }
    }
}

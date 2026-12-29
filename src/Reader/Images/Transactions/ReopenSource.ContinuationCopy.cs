namespace Apfs.Reader.Transactions;

internal sealed partial class ReopenSource
{
    internal sealed partial class Continuation
    {
        // No file has been created yet. The caller must own the source
        // through final publication, including after the drive is drained.
        internal VolumeTransaction Predecessor=>previous;
        internal ReopenSource Lease=>source;
        internal string? InputHistoryKey {get;private init;}
        internal void Verify(CancellationToken cancel)
        {
            source.Verify(cancel);
            Need(source.file.SameFile && previous.Generation==source.proof.Xid &&
                Sha256.Equals(source.proof.Sha256,StringComparison.OrdinalIgnoreCase),
                "continuation source changed");
        }

        internal void CopyInto(FreshImageFile stage,CancellationToken cancel)
        {
            Verify(cancel);
            Need(stage.Written==0,"continuation stage was not empty");
            var buffer=new byte[1<<20];
            try
            {
                while(stage.Written<Bytes)
                {
                    cancel.ThrowIfCancellationRequested();
                    source.file.Read(stage.Written,buffer);
                    stage.Append(buffer);
                }
                Verify(cancel);
            }
            finally{Array.Clear(buffer);}
        }
    }
}

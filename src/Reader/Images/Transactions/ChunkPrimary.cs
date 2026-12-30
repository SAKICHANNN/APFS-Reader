using Apfs.Core;

namespace Apfs.Reader.Transactions;

// One private writable session, including continuation from a verified
// publication. Block zero locates the ring. Only a finished image needs
// the new clean copy. See Apple File System Reference, pp. 8 and 26.
internal sealed class ChunkPrimary
{
    const int B=ChunkLayout.BlockSize;
    readonly byte[] original;
    readonly long opened;
    readonly long length;
    readonly Guid container;

    internal ChunkPrimary(ChunkVolume start)
    {
        Need(start.Verification.Mode==ChunkReadMode.Full);
        original=start.View.Page(0);
        opened=start.Xid;
        length=start.Layout.Length;
        container=new Guid(original.AsSpan(72,16),true);
    }

    static void Need(bool ok)
    {
        if(!ok)throw new InvalidDataException("Unexpected open APFS checkpoint or block zero.");
    }

    internal void ExpectOriginal(Span<byte> firstWindow)=>original.CopyTo(firstWindow);

    // Check the unmodified staging source using ordinary checkpoint discovery.
    // Separately verify the exact bytes of the proposed finished image.
    internal void Verify(ChunkVolume latest,ISource source,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        Need(latest.Verification.Mode==ChunkReadMode.Full && latest.Xid>=opened &&
            latest.Layout.Length==length && source.Length==length);
        var actual=new Container(source,cancel);
        Need(actual.Uuid==container && actual.Latest.Xid==(ulong)latest.Xid && actual.Log.IsEmpty);
        using var final=new FinalView(source,original,latest.View.Page(0));
        Need(latest.Verify(final,cancel:cancel)==latest.Verification);
        actual.VerifyStable(cancel);
    }

    // The verifier may read block zero in pieces. Require every covered
    // byte to match the original before substituting any part of that page.
    // This adapter owns no handle and cannot be used to open user images.
    sealed class FinalView(ISource source,byte[] original,byte[] final):ISource
    {
        public long Length=>source.Length;

        public void Read(long offset,Span<byte> bytes)
        {
            try
            {
                Bounds.Require(Length,offset,bytes.Length);
                source.Read(offset,bytes);
                if(offset>=B)return;
                int start=(int)offset,n=Math.Min(B-start,bytes.Length);
                Need(bytes[..n].SequenceEqual(original.AsSpan(start,n)));
                final.AsSpan(start,n).CopyTo(bytes);
            }
            catch{bytes.Clear();throw;}
        }

        public void Dispose(){}
    }
}

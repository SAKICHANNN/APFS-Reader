using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

// Private, exclusive temporary file only. Each window has a SHA-256 from
// the last accepted model. This index is never a final image digest.
internal sealed partial class FreshImageFile
{
    static readonly byte[] ZeroWindow=SHA256.HashData(new byte[MiB]);
    byte[]? windowDigests;
    bool chunksFinal;
    int auditCursor;

    static void Digest(ReadOnlySpan<byte> bytes,Span<byte> destination)
    {
        CheckRevision(bytes.Length==MiB);
        if(bytes.IndexOfAnyExcept((byte)0)<0)ZeroWindow.CopyTo(destination);
        else SHA256.HashData(bytes,destination);
    }

    Span<byte> Window(int index)=>windowDigests!.AsSpan(index*32,32);

    // This verifier gets neither a filename nor a writable callback. A
    // failed check poisons the entire stage, even after earlier barriers.
    sealed class WindowAudit(FreshImageFile owner,CancellationToken cancel):IDisposable
    {
        readonly byte[] disk=new byte[MiB],model=new byte[MiB];
        readonly HashSet<int> touched=[];

        void Read(int index)
        {
            cancel.ThrowIfCancellationRequested();
            var file=owner.guard.Stream;
            CheckRevision(file.Length==owner.StoredBytes && (uint)index<owner.length/MiB);
            file.Position=owner.Position((long)index*MiB,MiB);
            file.ReadExactly(disk);
        }

        internal void Check(int index)
        {
            Read(index);
            Span<byte> actual=stackalloc byte[32];
            Digest(disk,actual);
            CheckRevision(owner.Window(index).SequenceEqual(actual));
        }

        internal void Before(long offset,int bytes)
        {
            // Segments can cross a window, or share it with a later batch.
            int last=checked((int)((offset+bytes-1)/MiB));
            for(int i=checked((int)(offset/MiB));i<=last;i++)
                if(touched.Add(i))Check(i);
        }

        internal void After(ChunkVolume next)
        {
            CheckRevision(touched.Count>0);
            foreach(int index in touched.Order())
            {
                Read(index);
                next.View.Read((long)index*MiB,model);
                CheckRevision(model.AsSpan().SequenceEqual(disk));
                Digest(model,owner.Window(index));
            }
        }

        public void Dispose(){Array.Clear(disk);Array.Clear(model);}
    }

    // Check the current model against the sealed, still exclusive handle.
    // A repeated Flush must not trust a previous cached success. Revisit
    // block zero, rotate a second window, then verify all retained trees,
    // allocation metadata and file bodies via the actual stage.
    internal void InspectChunks(ChunkVolume latest,ISource reader,CancellationToken cancel=default)
    {
        lock(gate)
        {
            try
            {
                Require(Stage.Sealed);
                CheckRevision(!chunksFinal && !revisable && inspected && chunkToken==latest.VersionToken &&
                    ReferenceEquals(current,reader) && latest.Verification.Mode==ChunkReadMode.Full);
                CheckStage();
                using var windows=new WindowAudit(this,cancel);
                windows.Check(0);
                auditCursor=1+auditCursor%(latest.Layout.MiB-1);
                windows.Check(auditCursor);
                CheckRevision(latest.Verify(reader,cancel:cancel)==latest.Verification);
                Require(Stage.Sealed);
                CheckStage();
                cancel.ThrowIfCancellationRequested();
            }
            catch{Fail();throw;}
        }
    }

    // Full end-to-end verification is mandatory even for an empty drive,
    // an unchanged last generation and unused pages from previous slots.
    internal string FinishChunks(ChunkVolume latest,ISource reader,CancellationToken cancel=default)
    {
        lock(gate)
        {
            try
            {
                InspectChunks(latest,reader,cancel);
                string expected=latest.View.Sha256(cancel);
                CheckRevision(ValidDigest(expected) && (hash==null || expected==hash));
                CheckWhole(expected,cancel);
                Require(Stage.Sealed);
                chunksFinal=true;
                return hash=expected;
            }
            catch{Fail();throw;}
        }
    }
}

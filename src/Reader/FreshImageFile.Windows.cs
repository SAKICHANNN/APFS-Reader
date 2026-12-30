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
        int cached=-1;

        void Read(int index)
        {
            cancel.ThrowIfCancellationRequested();
            var file=owner.guard.Stream;
            CheckRevision(file.Length==owner.StoredBytes && (uint)index<owner.length/MiB);
            file.Position=owner.Position((long)index*MiB,MiB);
            file.ReadExactly(disk);
            cached=index;
        }

        internal void Check(int index)
        {
            Read(index);
            Span<byte> actual=stackalloc byte[32];
            Digest(disk,actual);
            CheckRevision(owner.Window(index).SequenceEqual(actual));
        }

        // Every proposed range is disjoint, including the EOF padding.
        // A verified window can supply the old bytes for a later range
        // even if we already wrote to a different part of that window.
        internal ReadOnlySpan<byte> Before(long offset,int bytes,bool compare)
        {
            long end=checked(offset+bytes);
            int first=checked((int)(offset/MiB)),last=checked((int)((end-1)/MiB));
            for(int i=first;i<=last;i++)
            {
                if(touched.Add(i))Check(i);
                if(!compare)continue;
                if(cached!=i)Read(i);
                long start=(long)i*MiB,from=Math.Max(start,offset);
                int size=(int)(Math.Min(start+MiB,end)-from);
                var slice=disk.AsSpan((int)(from-start),size);
                if(first==last)return slice;
                slice.CopyTo(model.AsSpan((int)(from-offset)));
            }
            return compare?model.AsSpan(0,bytes):default;
        }

        internal void After(ChunkVolume next)
        {
            CheckRevision(touched.Count>0);
            foreach(int index in touched.Order())
            {
                Read(index);
                next.View.Read((long)index*MiB,model);
                // The NTFS stage still contains the opening header. Audit
                // that exact page as well as every neighbouring byte.
                if(index==0)owner.chunkPrimary!.ExpectOriginal(model);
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
                chunkPrimary!.Verify(latest,reader,cancel);
                Require(Stage.Sealed);
                CheckStage();
                cancel.ThrowIfCancellationRequested();
            }
            catch{Fail();throw;}
        }
    }

    // A private stage can be left incomplete on failure. Do not expose
    // it under the requested filename or reopen its handle for repair.
    // Only the final drain writes block zero. Flush and verify it through
    // the real reader with no overlay before allowing publication.
    void FinishPrimary(ChunkVolume latest,ISource reader,CancellationToken cancel)
    {
        Require(Stage.Sealed);
        CheckStage();
        using(var windows=new WindowAudit(this,cancel))windows.Check(0);
        var header=latest.View.Page(0);
        cancel.ThrowIfCancellationRequested();
        var file=guard.Stream;
        file.Position=Position(0,PageBytes);
        file.Write(header);
        file.Flush(true);
        CheckStage();
        CheckRevision(latest.Verify(reader,cancel:cancel)==latest.Verification);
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
                if(hash==null)FinishPrimary(latest,reader,cancel);
                CheckWhole(expected,cancel);
                Require(Stage.Sealed);
                chunksFinal=true;
                return hash=expected;
            }
            catch{Fail();throw;}
        }
    }
}

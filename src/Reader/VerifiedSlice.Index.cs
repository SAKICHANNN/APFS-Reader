using System.Security.Cryptography;
using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Reader;

internal sealed partial class VerifiedSlice
{
    internal const string IndexProgress="核对分区索引和来源身份";
    internal const long MaxIndexedLength=16L<<40;
    readonly PartitionIndex? index;
    internal string? IndexSha256=>index?.Sha256;
    internal string? BindingSha256=>index?.Binding;

    // The caller supplies a separate, exclusively held, empty stream, and
    // binds a canonical, independently established source identity. Keep the
    // stream open for the life of the view. Only a returned view supplies a
    // trusted index pin. Never publish an aborted build or trust its contents.
    internal static VerifiedSlice OpenIndexed(ISource source,long expectedLength,Stream destination,
        string bindingSha256,string? expectedSha256=null,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)
    {
        Validate(source,expectedLength,MaxIndexedLength,expectedSha256,cancel);
        if(ReferenceEquals(source,destination))throw new ArgumentException("索引不能与来源共用同一通道。");
        var index=new PartitionIndex(destination,expectedLength,bindingSha256,true);
        return new(source,expectedLength,expectedSha256,cancel,progress,index);
    }

    // The complete serialized index digest must come from an independent
    // trusted receipt. A supplied source digest alone cannot authenticate
    // arbitrary per-block hashes. No bytes from the partition are read here.
    internal static VerifiedSlice Restore(ISource source,long expectedLength,Stream index,
        string bindingSha256,string trustedIndexSha256,string? expectedSha256=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        Validate(source,expectedLength,MaxIndexedLength,expectedSha256,cancel);
        RequirePin(trustedIndexSha256,nameof(trustedIndexSha256));
        if(ReferenceEquals(source,index))throw new ArgumentException("索引不能与来源共用同一通道。");
        return new(source,expectedLength,new PartitionIndex(index,expectedLength,bindingSha256,false),
            trustedIndexSha256,expectedSha256,cancel,progress);
    }

    VerifiedSlice(ISource source,long length,PartitionIndex index,string trusted,string? expected,
        CancellationToken cancel,IProgress<ScanProgress>? progress)
    {
        this.source=source;
        Length=length;
        this.index=index;
        hashes=[];
        Check(cancel);
        Sha256=index.Authenticate(trusted,expected,cancel,progress);
        Check(cancel);
    }

    static void RequirePin(string? value,string name)
    {
        if(value is not {Length:64} || !value.All(char.IsAsciiHexDigit) || value.All(c=>c=='0'))
            throw new ArgumentException("需要明确且非零的 SHA-256 关联摘要或可信索引指纹。",name);
    }

    // One SHA-256 per 1 MiB partition block, then a fixed footer. At 16 TiB
    // the stream is 512 MiB + 96 bytes. Only 256 KiB of page hashes stay
    // resident beside a single 64 KiB scratch page. Every allocation and
    // offset derives from the caller's checked length, never from the stream.
    sealed class PartitionIndex
    {
        const int Page=64<<10,Footer=96;
        readonly Stream stream;
        readonly long length;
        readonly int table;
        readonly byte[] roots,page=new byte[Page];
        int loaded=-1;
        bool awaitingConfirmation;
        internal string Binding {get;}
        internal string? Sha256 {get;private set;}

        internal PartitionIndex(Stream stream,long length,string binding,bool create)
        {
            ArgumentNullException.ThrowIfNull(stream);
            RequirePin(binding,nameof(binding));
            if(!stream.CanRead || !stream.CanSeek || create && !stream.CanWrite)
                throw new ArgumentException("索引需要可定位的读取通道，新建索引还需要写入权限。",nameof(stream));
            this.stream=stream;
            this.length=length;
            Binding=binding.ToUpperInvariant();
            table=checked((int)((length-1)/Block+1)*Digest);
            awaitingConfirmation=create;
            if(create)
            {
                if(stream.Length!=0 || stream.Position!=0)throw new IOException("只能在空白通道中创建分区索引。");
            }
            else CheckLength();
            roots=new byte[checked(((table-1)/Page+1)*Digest)];
        }

        static IOException Bad()=>new("分区索引的长度、身份或摘要不符，已停止读取。");
        internal void CheckLength()
        {
            if(stream.Length!=table+(awaitingConfirmation?0:Footer))throw Bad();
        }

        void Write(int at,ReadOnlySpan<byte> bytes)
        {
            if(stream.Length!=at || stream.Position!=at)throw Bad();
            stream.Write(bytes);
            if(stream.Length!=at+bytes.Length || stream.Position!=stream.Length)throw Bad();
        }

        internal void Append(int offset,ReadOnlySpan<byte> digest)
        {
            int within=offset%Page;
            digest.CopyTo(page.AsSpan(within,Digest));
            int used=within+Digest;
            if(used!=Page && offset+Digest!=table)return;
            var bytes=page.AsSpan(0,used);
            SHA256.HashData(bytes,Root(offset-within));
            Write(offset-within,bytes);
        }

        byte[] Trailer(string sourceSha256)
        {
            var footer=new byte[Footer];
            "APFSVSI1"u8.CopyTo(footer);
            WriteInt64LittleEndian(footer.AsSpan(8),length);
            WriteInt32LittleEndian(footer.AsSpan(16),Block);
            WriteInt32LittleEndian(footer.AsSpan(20),Page);
            // Bytes 24..31 are reserved and must be zero.
            Convert.FromHexString(sourceSha256).CopyTo(footer,32);
            Convert.FromHexString(Binding).CopyTo(footer,64);
            return footer;
        }

        // A failed second source pass must leave only the leaf table, never
        // a structurally complete index. A reopened stream always requires
        // the entire footer and the independent digest, even during reads.
        internal void FlushTable(CancellationToken cancel)
        {
            if(!awaitingConfirmation || stream.Position!=table)throw Bad();
            FlushAndCheck(cancel);
        }

        internal void Seal(string sourceSha256,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if(!awaitingConfirmation || loaded!=(table-1)/Page*Page)throw Bad();
            Write(table,Trailer(sourceSha256));
            awaitingConfirmation=false;
            FlushAndCheck(cancel);
        }

        void FlushAndCheck(CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if(stream is FileStream file)file.Flush(true);
            else stream.Flush();
            CheckLength();
            cancel.ThrowIfCancellationRequested();
        }

        void Read(int at,Span<byte> bytes,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            CheckLength();
            stream.Position=at;
            if(stream.Position!=at)throw Bad();
            int end=at+bytes.Length;
            // Never let a stale page in the reusable buffer stand in for a
            // broken stream implementation that reports an unwritten range.
            bytes.Clear();
            while(!bytes.IsEmpty)
            {
                cancel.ThrowIfCancellationRequested();
                int n=stream.Read(bytes);
                if(n<=0 || n>bytes.Length)throw Bad();
                bytes=bytes[n..];
            }
            if(stream.Position!=end)throw Bad();
            CheckLength();
            cancel.ThrowIfCancellationRequested();
        }

        Span<byte> Root(int at)=>roots.AsSpan(at/Page*Digest,Digest);

        ReadOnlySpan<byte> Load(int at,bool verify,CancellationToken cancel)
        {
            var bytes=page.AsSpan(0,Math.Min(Page,table-at));
            Read(at,bytes,cancel);
            Span<byte> actual=stackalloc byte[Digest];
            SHA256.HashData(bytes,actual);
            if(verify)
            {
                if(!actual.SequenceEqual(Root(at)))throw Bad();
            }
            else actual.CopyTo(Root(at));
            return bytes;
        }

        internal void Get(int offset,Span<byte> digest,bool confirming,CancellationToken cancel)
        {
            int at=offset-offset%Page;
            // During the full confirmation sweep consume each authenticated
            // page once. Ordinary requests always verify a fresh index page.
            if(!confirming || loaded!=at)
            {
                Load(at,true,cancel);
                loaded=at;
            }
            page.AsSpan(offset-at,Digest).CopyTo(digest);
        }

        // For a new capture compare the stream with the page pins produced
        // directly from the first source pass. For a reopen, the provisional
        // pins are inaccessible until the independent whole-stream check.
        internal string Authenticate(string? trusted,string? expected,CancellationToken cancel,
            IProgress<ScanProgress>? progress)
        {
            if(awaitingConfirmation)throw Bad();
            var trailer=new byte[Footer];
            Read(table,trailer,cancel);
            string raw=Convert.ToHexString(trailer.AsSpan(32,Digest));
            if(!trailer.AsSpan().SequenceEqual(Trailer(raw)) ||
                expected!=null && !raw.Equals(expected,StringComparison.OrdinalIgnoreCase))throw Bad();
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            const string step=IndexProgress;
            progress?.Report(new(step,0,table){PartitionStage=PartitionScanStage.CheckIndex});
            for(int at=0;at<table;at+=Page)
            {
                var bytes=Load(at,trusted==null,cancel);
                digest.AppendData(bytes);
                int done=at+bytes.Length;
                if(done==table || done%(16<<20)==0)progress?.Report(new(step,done,table){PartitionStage=PartitionScanStage.CheckIndex});
            }
            digest.AppendData(trailer);
            var actual=Convert.ToHexString(digest.GetHashAndReset());
            if(trusted!=null && !actual.Equals(trusted,StringComparison.OrdinalIgnoreCase))throw Bad();
            CheckLength();
            cancel.ThrowIfCancellationRequested();
            Sha256=actual;
            return raw;
        }
    }
}

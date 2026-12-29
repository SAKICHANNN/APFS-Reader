using Apfs.Reader.Transactions;
using Apfs.Mount;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal sealed record LabChunkVectorResult(long Length,string ImageSha256,string PackageSha256,int Runs,long Bytes);

// APFSVEC1 + LE64 logical length. Each LE64 byte offset, LE32 byte count
// is followed by that many bytes. Missing pages reconstruct as zeroes.
// The pair (logical length, 0) precedes the raw 32-byte image SHA-256.
// PackageSha256 is out of band and covers everything through that digest.
internal static class LabChunkVector
{
    const int Page=4096,Window=1<<20,Limit=48<<20,Record=12,Trailer=Record+32;

    // Only for pinned, synthetic page views. The caller owns a fresh stream,
    // including flushing, discarding partial output on failure, and verifying
    // its final length and package hash before using it outside this process.
    internal static LabChunkVectorResult Export(ChunkPageView source,Stream output,CancellationToken cancel=default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(output);
        cancel.ThrowIfCancellationRequested();
        long length=source.Length;
        if(ChunkLayout.For(checked((int)(length/Window))).Length!=length)
            throw new InvalidDataException("Unsupported vector length.");
        if(!output.CanWrite || output.CanSeek && (output.Position!=0 || output.Length!=0))
            throw new ArgumentException("Expected an empty, writable output stream.",nameof(output));

        using var image=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var package=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long written=0;
        int runs=0;
        void Emit(ReadOnlySpan<byte> data)
        {
            cancel.ThrowIfCancellationRequested();
            output.Write(data);
            cancel.ThrowIfCancellationRequested();
            package.AppendData(data);
            written+=data.Length;
        }

        var buffer=new byte[Window];
        try
        {
            Span<byte> header=stackalloc byte[16];
            "APFSVEC1"u8.CopyTo(header);
            WriteUInt64LittleEndian(header[8..],(ulong)length);
            Span<byte> record=stackalloc byte[Record];
            for(long at=0;at<length;at+=Window)
            {
                cancel.ThrowIfCancellationRequested();
                source.Read(at,buffer);
                cancel.ThrowIfCancellationRequested();
                if(at==0)Emit(header);
                var bytes=buffer.AsSpan();
                image.AppendData(bytes);
                if(!bytes.ContainsAnyExcept((byte)0))continue;
                // Maximal nonzero-page runs, always split at absolute
                // 1 MiB boundaries, regardless of backing extent boundaries.
                for(int pos=0;pos<Window;)
                {
                    if(!bytes.Slice(pos,Page).ContainsAnyExcept((byte)0)){pos+=Page;continue;}
                    int start=pos;
                    do{pos+=Page;}while(pos<Window && bytes.Slice(pos,Page).ContainsAnyExcept((byte)0));
                    int count=pos-start;
                    if(written+Record+count+Trailer>Limit)
                        throw new InvalidDataException("APFS vector would exceed 48 MiB.");
                    WriteUInt64LittleEndian(record,(ulong)(at+start));
                    WriteUInt32LittleEndian(record[8..],(uint)count);
                    Emit(record);
                    Emit(bytes.Slice(start,count));
                    runs++;
                }
            }

            var digest=image.GetHashAndReset();
            WriteUInt64LittleEndian(record,(ulong)length);
            WriteUInt32LittleEndian(record[8..],0);
            Emit(record);
            Emit(digest);
            if(output.CanSeek && (output.Length!=written || output.Position!=written))
                throw new IOException("Incomplete APFS vector output.");
            cancel.ThrowIfCancellationRequested();
            return new(length,Convert.ToHexString(digest),Convert.ToHexString(package.GetHashAndReset()),runs,written);
        }
        finally{Array.Clear(buffer);}
    }
}

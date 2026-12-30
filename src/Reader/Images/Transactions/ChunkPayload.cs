using System.Security.Cryptography;

namespace Apfs.Reader.Transactions;

// Fingerprint each 512 KiB write window during the first full comparison.
// Windows restart at each file. The final window excludes the separately
// checked zero padding. No extra source pass or retained file data.
internal sealed class ChunkPayload:IDisposable
{
    internal const int Window=512*1024;
    const int Digest=SHA256.HashSizeInBytes;
    readonly IncrementalHash hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    readonly byte[] bytes;
    int written,buffered;

    internal static int Size(long length)=>checked((int)((length+Window-1)/Window)*Digest);
    internal ChunkPayload(ChunkCatalog catalog)=>bytes=new byte[catalog.Extents.Sum(e=>Size(e.Length))];

    internal void Append(ReadOnlySpan<byte> data,bool last)
    {
        while(!data.IsEmpty)
        {
            int take=Math.Min(data.Length,Window-buffered);
            hash.AppendData(data[..take]);
            buffered+=take;
            data=data[take..];
            if(buffered==Window || last && data.IsEmpty)
            {
                written+=hash.GetHashAndReset(bytes.AsSpan(written,Digest));
                buffered=0;
            }
        }
    }

    internal byte[] Finish()
    {
        if(buffered!=0 || written!=bytes.Length)
            throw new InvalidDataException("Incomplete APFS payload fingerprint.");
        return bytes;
    }

    internal static void Check(ReadOnlySpan<byte> digests,int index,ReadOnlySpan<byte> data)
    {
        Span<byte> sum=stackalloc byte[Digest];
        SHA256.HashData(data,sum);
        if(!sum.SequenceEqual(digests.Slice(checked(index*Digest),Digest)))
            throw new InvalidDataException("APFS payload changed after verification.");
    }

    public void Dispose()=>hash.Dispose();
}

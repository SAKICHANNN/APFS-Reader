namespace Apfs.Reader.Images;

internal sealed partial class FreshImage
{
    int Floor(long at)
    {
        int lo=0,hi=bodies.Count;
        while(lo<hi)
        {
            int mid=(lo+hi)/2;
            if(bodies[mid].Start<=at)lo=mid+1;
            else hi=mid;
        }
        return lo-1;
    }

    // The backing file is deliberately abstract here. Missing metadata
    // pages, file tail slack, and unallocated storage are always zero.
    public void Read(long offset,Span<byte> destination)
    {
        try
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(offset<0 || offset>Length-destination.Length)
                throw new ArgumentOutOfRangeException(nameof(offset));
            var rest=destination;
            while(!rest.IsEmpty)
            {
                // Construction confines both metadata and file bodies to the
                // allocated prefix. The entire remaining suffix is zero, even
                // when this request straddles the last metadata page.
                if(offset>=UsedBytes)
                {
                    rest.Clear();
                    break;
                }
                int block=(int)(offset/Block),within=(int)(offset%Block);
                int take=Math.Min(rest.Length,Block-within);
                int index;
                if(pages.TryGetValue(block,out byte[]? page))
                    page.AsSpan(within,take).CopyTo(rest);
                else if(block>=first && (index=Floor(offset))>=0 &&
                    offset-bodies[index].Start<bodies[index].Length)
                {
                    var file=bodies[index];
                    long at=offset-file.Start;
                    take=(int)Math.Min(rest.Length,file.Length-at);
                    if(read(file.Id,at,rest[..take])!=take)throw new EndOfStreamException("Incomplete image payload.");
                }
                else rest[..take].Clear();
                offset+=take;
                rest=rest[take..];
            }
        }
        catch
        {
            destination.Clear();
            throw;
        }
    }

    public void Dispose()=>disposed=true;
}

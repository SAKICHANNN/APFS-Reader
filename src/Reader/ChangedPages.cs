using Apfs.Reader.Transactions;

namespace Apfs.Reader;

// Both inputs cover the same page-aligned range of the private staging
// file, including padding at EOF. Yield only contiguous runs of changes.
internal ref struct ChangedPages
{
    const int Page=ChunkLayout.BlockSize;
    readonly ReadOnlySpan<byte> before,after;
    int at;

    internal ChangedPages(ReadOnlySpan<byte> before,ReadOnlySpan<byte> after)
    {
        if(before.Length!=after.Length || after.Length%Page!=0 || after.Length>ChunkPayload.Window)
            throw new ArgumentException("Invalid APFS payload window.");
        this.before=before;
        this.after=after;
    }

    public readonly ChangedPages GetEnumerator()=>this;
    public (int Offset,int Length) Current {get;private set;}

    readonly bool Same()=>before.Slice(at,Page).SequenceEqual(after.Slice(at,Page));

    public bool MoveNext()
    {
        while(at<after.Length && Same())at+=Page;
        if(at==after.Length)return false;
        int start=at;
        do{at+=Page;}while(at<after.Length && !Same());
        Current=(start,at-start);
        return true;
    }
}

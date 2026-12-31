using Apfs.Core;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    // A physical reference can split a file extent or cover several of
    // them. The owner of an attribute can also differ from its stream ID.
    // Keep both identities and compare ranges without expanding per page.
    readonly record struct Owned(int First,int End,ulong Stream,ulong Logical,ulong Owner)
    {
        internal ulong Offset(int page)=>Logical+(uint)(page-First);
    }
    readonly Owned[] ownership;

    Owned[] ReadOwnership(ImageTreeRecord[] references,CancellationToken cancel)
    {
        var streams=new List<Owned>();
        foreach(var row in Catalog.Records)
        {
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> key=row.Key,value=row.Value;
            if(key.U64(0)>>60!=8)continue;
            Need(key.Length==16 && value.Length==24,"file extent shape");
            ulong id=key.U64(0)&Mask,offset=key.U64(8),size=value.U64(0);
            Need(id>0 && offset%B==0 && size>0 && size%B==0 && size>>56==0 &&
                offset<=ulong.MaxValue-size && value.U64(16)==0,"unsupported file extent");
            if(value.U64(8)==0)continue;
            int first=Address(value.U64(8));
            Need(size/B<=(ulong)(BlockCount-first),"file extent bounds");
            streams.Add(new(first,first+(int)(size/B),id,offset/B,0));
        }
        streams.Sort((a,b)=>a.First.CompareTo(b.First));
        var result=new List<Owned>();
        int i=0,used=0;
        foreach(var row in references)
        {
            cancel.ThrowIfCancellationRequested();
            ReadOnlySpan<byte> key=row.Key,value=row.Value;
            int at=Address(key.U64(0)&Mask),end=at+(int)(value.U64(0)&Mask);
            ulong owner=value.U64(8);
            Need(owner>0 && owner<=Mask,"unresolved extent owner");
            while(at<end)
            {
                Need(i<streams.Count && streams[i].First+used==at,"file and physical coverage disagree");
                var stream=streams[i];
                int stop=Math.Min(end,stream.End);
                result.Add(new(at,stop,stream.Stream,stream.Offset(at),owner));
                used+=stop-at;
                at=stop;
                if(at==stream.End){i++;used=0;}
            }
        }
        Need(i==streams.Count && used==0,"uncounted physical file range");
        return [..result];
    }

    void CheckRetainedData(ExistingVolume older)
    {
        var before=older.ownership;
        int i=0,j=0;
        while(i<before.Length && j<ownership.Length)
        {
            var a=before[i];
            var b=ownership[j];
            int first=Math.Max(a.First,b.First);
            if(first<Math.Min(a.End,b.End))
                Need(a.Owner==b.Owner && a.Stream==b.Stream && a.Offset(first)==b.Offset(first),
                    "retained data changed owner, stream or logical offset");
            if(a.End<=b.End)i++;
            if(b.End<=a.End)j++;
        }
    }
}

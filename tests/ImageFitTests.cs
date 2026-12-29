using Apfs.Reader;
using Apfs.Reader.Images;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ImageFitTests()
    {
        int before=count;
        const int block=4096;
        static int Unread(ulong id,long offset,Span<byte> bytes)=>throw new Exception("payload read during sizing");
        static FreshImage Fit(FreshItem[] items,int? size=null,CancellationToken cancel=default)=>
            FreshImage.PlanExport(size,"Studio",FreshTime+1000,items,Unread,_=>{},(_,_)=>{},cancel);
        static FreshItem[] One(long length)=>[NewItem(16,2,"Sample.bin",length)];

        using(var blank=Fit([]))
            Require(blank.Length==(4L<<20) && !InspectFresh(blank).Root.Children.Any(),"empty image");
        Reject<OperationCanceledException>(()=>Fit([],cancel:new(true)),"cancel sizing");
        Reject<InvalidDataException>(()=>Fit([NewItem(16,2,"/")]),"invalid name");
        Reject<InvalidDataException>(()=>Fit([NewItem(16,2,"a"),NewItem(16,2,"b")]),"duplicate ID");
        Reject<InvalidDataException>(()=>Fit(One(long.MaxValue)),"outside maximum profile");
        Reject<ArgumentOutOfRangeException>(()=>Fit([],3),"no rounding of explicit profile");

        var sizes=NativeImages.SizesMiB;
        for(int i=0;i<sizes.Count;i++)
        {
            int size=sizes[i];
            using var tiny=Fresh(size,One(1),Unread);
            long reserve=Math.Max(16,tiny.Length/block/100)*block;
            long last=tiny.Length-reserve-(tiny.UsedBytes-block);
            using var exact=Fit(One(last));
            Require(exact.Length==tiny.Length && exact.Length-exact.UsedBytes==reserve,"last available extent");
            using var under=Fit(One(last-1));
            Require(under.Length==exact.Length && under.UsedBytes==exact.UsedBytes,"allocation rounding");
            Reject<InvalidDataException>(()=>Fit(One(last+1),size),"explicit size never widened");
            if(i+1<sizes.Count)
            {
                using var next=Fit(One(last+1));
                Require(next.Length==(long)sizes[i+1]<<20,"one byte grows by one profile");
            }
            else Reject<InvalidDataException>(()=>Fit(One(last+1)),"maximum includes free space reserve");
        }

        // The raw file bytes fit 4 MiB. The directory index does not.
        var entries=One(3L<<20).ToList();
        for(int i=0;i<1600;i++)
            entries.Add(NewItem((ulong)i+17,2,new string('x',120)+i.ToString("D4")));
        using(var dataOnly=Fit(One(3L<<20)))
            Require(dataOnly.Length==4L<<20,"plain data fits");
        Reject<InvalidDataException>(()=>Fresh(4,entries,Unread),"directory cannot fit same size");
        using(var withNames=Fit(entries.ToArray()))
            Require(withNames.Length==16L<<20,"all index pages contribute");
        Console.WriteLine($"PASS  {count-before} automatic sizing checks across {sizes.Count} image profiles");
    }
}

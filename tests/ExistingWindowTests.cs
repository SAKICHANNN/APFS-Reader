using Apfs.Mount;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Keep the original exhaustive comparison as an independent oracle.
    // Compare both the next flush and a replay from the initial journal.
    static void CheckWindowCharges()
    {
        const int unit=WorkspaceData.Page;
        static long Scan(WorkspaceData? before,WorkspaceData data,long size,long start,int count)
        {
            long bytes=0;
            for(long at=0;at<size;at+=unit)
            {
                int n=(int)Math.Min(unit,size-at);
                if((count==0 || start>=at+n || start+count<=at) && Same(at,n))continue;
                bytes+=(n+Bs-1)/Bs*Bs;
            }
            return bytes;

            bool Same(long at,int n)
            {
                if(before==null || at>before.Length-n ||
                    n%Bs!=0 && (before.Length!=size || data.Length!=size))return false;
                bool a=before.PageIndex.TryGetValue(at/unit,out var left);
                bool b=data.PageIndex.TryGetValue(at/unit,out var right);
                // Model the post-resize row. Shortening stored data
                // replaces the record even when the prefix is unchanged.
                if(b && right.Length>n)return false;
                if(a || b)return a && b && left==right;
                return Math.Clamp(before.SourceLimit-at,0,n)==Math.Clamp(data.SourceLimit-at,0,n);
            }
        }

        void Compare(WorkspaceData? before,WorkspaceData data,long size,long at=0,int n=0)
        {
            long expected=Scan(before,data,size,at,n);
            Require(ExistingVolume.WindowCharge(before,data,size,at,n)==expected,
                $"journal charge at {at} for {n} in {size}, expected {expected}");
        }

        var random=new Random(470319);
        string hash=new('B',64);
        WorkspaceData Make(long length,long limit,int kind)
        {
            var blocks=new SortedDictionary<long,WorkspaceChunk>();
            for(long key=0;key*unit<length;key++)
            {
                if(kind==0 || kind!=1 && random.Next(4)==0)continue;
                long offset=Bs+(key*2+(kind==2?random.Next(2):0))*(unit+Bs);
                int size=(int)Math.Min(unit,length-key*unit);
                blocks.Add(key,new(offset,size,hash));
            }
            return new(length,limit,blocks);
        }

        long Edge(long n)=>random.Next(6) switch
        {
            0=>0,1=>n,2=>n/unit*unit,3=>n/Bs*Bs,4=>Math.Max(0,n-1),_=>random.NextInt64(n+1)
        };
        for(int i=0;i<4096;i++)
        {
            long length=Edge(random.Next(1,32)*unit);
            long prior=Edge(random.Next(1,32)*unit);
            var data=Make(length,Edge(length),random.Next(3));
            WorkspaceData? before=(i%8) switch
            {
                0=>null,1=>data,2=>WorkspaceData.Original(0),
                3=>new(length,Edge(length),data.Blocks),
                _=>Make(prior,Edge(prior),random.Next(3))
            };
            long size=Edge(random.Next(1,32)*unit);
            long at=Edge(size);
            Compare(before,data,length);
            Compare(before,data,size);
            Compare(before,data,size,at,(int)Edge(size-at));
        }

        const long max=64L<<30;
        var original=WorkspaceData.Original(max);
        var patch=new WorkspaceData(max,max,new()
        {
            [0]=new(Bs,unit,hash),
            [max/unit-1]=new(18*Bs,unit,hash)
        });
        Compare(original,patch,max,max/2-1,2);
        Compare(patch,original,max-Bs);
        Compare(original,original,max,max-1,1);
        Compare(patch,patch,max-1);
        Compare(patch,patch,max-Bs);
        Compare(patch,patch,Bs);
        Compare(patch,patch,unit);
        var shortRow=new WorkspaceData(unit,0,new(){{0,new(Bs,Bs,hash)}});
        Require(ExistingVolume.WindowCharge(shortRow,shortRow,Bs,0,0)==0 &&
            ExistingVolume.WindowCharge(shortRow,shortRow,2*Bs,0,0)==0 &&
            ExistingVolume.WindowCharge(patch,patch,Bs,0,0)==Bs,"only stored bytes force a new row");
        Compare(null,patch,max-1);

        // Different source cutoffs straddle the same journal window.
        // The shared row hides that difference until a write touches it.
        var one=new WorkspaceData(3*unit,unit-1,new(){{0,new(Bs,unit,hash)}});
        var two=new WorkspaceData(3*unit,unit,new(){{0,new(Bs,unit,hash)}});
        Compare(one,two,two.Length);
        Compare(one,two,two.Length,unit-1,2);
        Compare(two,one,one.Length-1,0,unit);
        Compare(two,WorkspaceData.Original(3*unit),3*unit,unit,unit);

        // Exercise a long series of one-byte proposals on a full-size
        // logical stream with only two local rows. No disk I/O or timing gate.
        const int proposals=4096;
        long sum=0;
        var clock=System.Diagnostics.Stopwatch.StartNew();
        for(int i=1;i<=proposals;i++)
        {
            long pos=max-(long)(i+1)*unit;
            sum+=ExistingVolume.WindowCharge(original,patch,max,pos,1);
        }
        clock.Stop();
        Require(sum==3L*proposals*unit,"two overrides and one different write per proposal");
        Console.WriteLine($"WINDOWS  {proposals} sparse 64 GiB estimates in {clock.Elapsed.TotalMilliseconds:F2} ms");
    }
}

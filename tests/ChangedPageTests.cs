using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void ChangedPageTests()
    {
        const int page=4096,limit=128*page;
        var prior=new byte[limit+2];
        new Random(419).NextBytes(prior);
        var target=prior.ToArray();
        var replay=prior.ToArray();
        int cases=0;
        void Check(int pages,Func<int,bool> changed)
        {
            int length=pages*page;
            prior.AsSpan(0,length+2).CopyTo(target);
            prior.AsSpan(0,length+2).CopyTo(replay);
            int expected=0,groups=0;
            for(int i=0;i<pages;i++)
            {
                if(!changed(i))continue;
                expected+=page;
                if(i==0 || !changed(i-1))groups++;
                int at=1+i*page+(i%2==0?0:page-1);
                if(i%3==0)target.AsSpan(1+i*page,page).Clear();
                else target[at]^=1;
            }
            int end=-1,bytes=0,count=0;
            foreach(var (at,n) in new ChangedPages(prior.AsSpan(1,length),target.AsSpan(1,length)))
            {
                Require(at>end && at%page==0 && n>0 && n%page==0 && at+n<=length,"ordered coalesced page runs");
                target.AsSpan(at+1,n).CopyTo(replay.AsSpan(at+1));
                end=at+n;
                bytes+=n;
                count++;
            }
            Require(count==groups && bytes==expected &&
                replay.AsSpan(0,length+2).SequenceEqual(target.AsSpan(0,length+2)),"exact delta, untouched guards");
            cases++;
        }
        Check(0,_=>false);
        for(int mask=0;mask<1024;mask++)Check(10,i=>(mask&(1<<i))!=0);
        Check(128,_=>false);
        Check(128,_=>true);
        Check(128,i=>i%2==1);
        Check(128,i=>i==0 || i==127);
        Check(128,i=>i>=23 && i<=119);
        static void Compare(int a,int b)=>_ = new ChangedPages(new byte[a],new byte[b]).MoveNext();
        Reject<ArgumentException>(()=>Compare(page,page*2),"asymmetric input");
        Reject<ArgumentException>(()=>Compare(page-1,page-1),"unaligned input");
        Reject<ArgumentException>(()=>Compare(limit+page,limit+page),"oversized window");
        Console.WriteLine($"PASS  {cases} payload page patterns");
    }
}

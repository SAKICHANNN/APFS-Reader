using Apfs.Core;
using Apfs.Reader;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void FragmentChecks()
    {
        const int b=VerifiedSlice.Block,page=4096;
        byte[] source=new byte[3*b+page];
        var random=new Random(823);
        random.NextBytes(source);
        var probe=new ProbePartition(source);
        using var table=new MemoryStream();
        string pin;
        using(var initial=VerifiedSlice.OpenIndexed(probe,source.Length,table,FixtureBinding))
            pin=initial.IndexSha256!;
        string original=Convert.ToHexString(SHA256.HashData(source));

        VerifiedSlice Open()=>VerifiedSlice.Restore(probe,source.Length,table,FixtureBinding,pin,original);
        static Run[] Map(params int[] pages)=>pages.Select((p,i)=>new Run(i*page,p*page,page)).ToArray();
        ExtentData Layout(Run[] runs)=>new(runs,runs.Sum(r=>r.Count),source.Length,page,
            runs.Where(r=>r.Physical==0).Sum(r=>r.Count));
        int checks=count;
        using(var active=Open())
        {
            byte[] output=new byte[257*page+2];
            byte[] want=new byte[257*page];
            void Match(Run[] runs,int start,int n,int requests,bool cancellable)
            {
                var file=Layout(runs);
                want.AsSpan().Clear();
                foreach(var r in runs)
                    if(r.Physical>0)source.AsSpan((int)r.Physical,(int)r.Count).CopyTo(want.AsSpan((int)r.Logical));
                int before=probe.Reads;
                output.AsSpan().Fill(109);
                using var cancellation=new CancellationTokenSource();
                if(cancellable)file.Read(active,start,output.AsSpan(1,n),cancellation.Token);
                else file.Read(active,start,output.AsSpan(1,n));
                Require(probe.Reads==before+requests && output[0]==109 && output[n+1]==109 &&
                    output.AsSpan(1,n).SequenceEqual(want.AsSpan(start,n)),"logical bytes, untouched bounds and first-use count");
            }
            Match(Map(1,255,17,1),17,4*page-19,1,false);
            Match(Map(768,3,768,0,4,0),page-1,4*page,2,true);
            Match(Map(0,0,0),10,2*page,0,false);
            Match(Map(0,1,0,2),0,4*page,1,true);
            Match([new(0,255*page,3*page),new(3*page,page,page)],15,4*page-15,2,false);
            Match([new(0,page,b),new(b,3*b,page)],0,b+page,3,true);
            foreach(int n in new[]{63,64,65,127,128,129,256,257})
            {
                var layout=Map(Enumerable.Range(0,n).Select(i=>1+(i*109)%233).ToArray());
                Match(layout,0,n*page,1,false);
                var contiguous=Map(Enumerable.Range(1,n).ToArray());
                Match(contiguous,0,n*page,n<256?1:2,true);
            }
            var tail=Map(Enumerable.Repeat(768,72).ToArray());
            Match(tail,5,72*page-5,1,true);
            // Revisit a block across batches only if the previous transfer
            // has left that exact block in the buffer, even for a short tail.
            var alternating=Map(Enumerable.Range(0,130).Select(i=>i%2==0?1:768).ToArray());
            Match(alternating,0,130*page,6,false);
            Match(Map([..Enumerable.Repeat(4,63),768,768,1]),0,66*page,3,true);
            const long hole=(1L<<36)-page;
            var sparse=Layout([new(0,0,hole),new(hole,4096,page),new(hole+page,b,page)]);
            int prior=probe.Reads;
            sparse.Read(active,hole-17,output.AsSpan(0,page+18));
            Require(probe.Reads==prior+2 && !output.AsSpan(0,17).ContainsAnyExcept((byte)0) &&
                output.AsSpan(17,page).SequenceEqual(source.AsSpan(page,page)) && output[17+page]==source[b],
                "sparse offsets are not partition offsets");

            // Random short reads, independently count distinct non-zero
            // physical blocks. No case here exceeds a single plan.
            for(int i=0;i<128;i++)
            {
                int n=random.Next(2,62),start=random.Next(n*page);
                int length=random.Next(1,n*page-start+1);
                var indices=Enumerable.Range(0,n).Select(_=>random.Next(6)==0?0:random.Next(1,769)).ToArray();
                var touched=indices[(start/page)..((start+length+page-1)/page)];
                int expected=touched.Where(p=>p!=0).Select(p=>p/256).Distinct().Count();
                Match(Map(indices),start,length,expected,(i&1)==0);
            }
        }

        var mapped=Layout(Map(768,1,0,768,300,5,520));
        foreach(var how in new[]{"cancel","index","corrupt","loss","truncated","wrong-size","read-error"})
        {
            using var active=Open();
            using var stop=new CancellationTokenSource();
            int prior=probe.Reads,notices=0;
            var contents=new byte[7*page+2];
            active.Invalidated+=_=>notices++;
            mapped.Read(active,0,contents.AsSpan(1,7*page));
            Require(probe.Reads==prior+4,"only one fresh transfer for each checked unit");
            prior=probe.Reads;
            contents.AsSpan().Fill(93);
            // First use is block 3, then 0, 1, 2. Failure on block 0 must
            // clear the earlier non-contiguous outputs and stop before 1.
            if(how=="corrupt")source[b-1]^=1;
            if(how=="index")table.GetBuffer()[0]^=1;
            probe.After=()=>
            {
                if(probe.Reads!=prior+2)return;
                if(how=="cancel")stop.Cancel();
                if(how=="loss"){stop.Cancel();probe.InterruptionReason="lost";}
                if(how=="wrong-size")probe.Size--;
                if(how=="read-error")throw new IOException("second block");
                if(how=="truncated")table.SetLength(table.Length-1);
            };
            void Request()=>mapped.Read(active,0,contents.AsSpan(1,7*page),stop.Token);
            var end=table.GetBuffer()[(int)table.Length-1];
            if(how=="cancel")Reject<OperationCanceledException>(Request,"bounded cancellation after partial output");
            else Reject<IOException>(Request,how);
            Require(probe.Reads-prior==(how=="index"?0:2) && contents[0]==93 && contents[^1]==93 &&
                !contents.AsSpan(1,7*page).ContainsAnyExcept((byte)0),"clear full output on first failure "+how);
            probe.After=null;
            if(how=="corrupt")source[b-1]^=1;
            if(how=="index")table.GetBuffer()[0]^=1;
            if(how=="truncated"){table.SetLength(table.Length+1);table.GetBuffer()[(int)table.Length-1]=end;}
            probe.Size=source.Length;probe.InterruptionReason=null;
            if(how=="cancel")
            {
                mapped.Read(active,0,contents.AsSpan(1,7*page));
                Require(notices==0 && active.InterruptionReason==null && probe.Reads==prior+6,"new request after clean cancel");
            }
            else
            {
                int failed=probe.Reads;
                Reject<IOException>(()=>mapped.Read(active,0,contents.AsSpan(1,7*page)),"no revival");
                Require(notices==1 && active.InterruptionReason!=null && probe.Reads==failed,"terminal exactly once");
            }
        }
        Require(Convert.ToHexString(SHA256.HashData(source))==original && Convert.ToHexString(SHA256.HashData(table.ToArray()))==pin,
            "restored fixture and index after fault simulation");
        Console.WriteLine($"PASS  {count-checks} fragmented verified transfer checks, block order, sparse offsets, abort and no stale bytes");
    }
}

using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    internal static void WorkspaceRangeReadTests()
    {
        int before=count;
        const int block=VerifiedSlice.Block,page=WorkspaceData.Page;
        byte[] raw=new byte[3*block];
        new Random(32813).NextBytes(raw);
        var source=new BufferSource(raw);
        using var index=new MemoryStream();
        using var view=VerifiedSlice.OpenIndexed(source,raw.Length,index,FixtureBinding);
        var extents=new ExtentData([new(0,block,page),new(page,block+page,2*block-page)],2*block,raw.Length,4096);
        var file=WorkspaceData.Original(2*block);
        var calls=new List<(long,int)>();
        void Read(long at,Span<byte> dest)
        {
            calls.Add((at,dest.Length));
            extents.Read(view,at,dest);
        }
        // Reproduce the old per-page reads through the same authenticated view.
        // These source-only maps require no local log or filesystem access.
        long bytes=0;
        source.ReadTrace=(_,length)=>bytes+=length;
        void Compare(int start,int oldReads,int newReads)
        {
            byte[] prior=new byte[block],current=new byte[block];
            bytes=0;
            for(int done=0;done<block;)
            {
                int n=Math.Min(page-(start+done)%page,block-done);
                extents.Read(view,start+done,prior.AsSpan(done,n));
                done+=n;
            }
            Require(bytes==(long)oldReads*block,"per-page verified source byte count");
            bytes=0;
            calls.Clear();
            Require(file.Read(null!,Read,start,current)==block && calls.SequenceEqual([((long)start,block)]) &&
                bytes==(long)newReads*block && current.AsSpan().SequenceEqual(prior) &&
                current.AsSpan().SequenceEqual(raw.AsSpan(block+start,block)),"bounded coalesced verified read");
        }
        Compare(0,16,1);
        Compare(7,17,2);

        byte[] output=new byte[2*block+3];
        output.AsSpan().Fill(9);
        calls.Clear();
        Require(file.Read(null!,Read,0,output)==2*block && calls.SequenceEqual([(0L,block),((long)block,block)]) &&
            output.AsSpan(0,2*block).SequenceEqual(raw.AsSpan(block)) && output[^3..] is [9,9,9],"request cap and EOF");
        var limited=new WorkspaceData(5*page,page*3+3,[]);
        calls.Clear();
        Require(limited.Read(null!,Read,page-1,output)==4*page+1 && calls.SequenceEqual([(page-1L,2*page+4)]) &&
            output.AsSpan(0,2*page+4).SequenceEqual(raw.AsSpan(block+page-1,2*page+4)) &&
            !output.AsSpan(2*page+4,2*page-3).ContainsAnyExcept((byte)0),"truncate then extend never reads discarded tail");

        var covered=new WorkspaceData(7*page,7*page,new(){{3,new(4096,page,new string('0',64))}});
        covered.Validate(7*page);
        var huge=new WorkspaceData(long.MaxValue,long.MaxValue-17,covered.Blocks);
        huge.Validate(long.MaxValue);
        const long tail=long.MaxValue-(2*page+11);
        void Tail(long at,Span<byte> dest)
        {
            Require(at==tail && dest.Length==2*page-6,"stop before truncated tail near signed limit");
            dest.Fill(7);
        }
        output.AsSpan().Fill(9);
        Require(huge.Read(null!,Tail,tail,output)==2*page+11 && !output.AsSpan(0,2*page-6).ContainsAnyExcept((byte)7) &&
            !output.AsSpan(2*page-6,17).ContainsAnyExcept((byte)0) && output[2*page+11]==9,"signed limit and EOF");
        void StopBeforeLocal(long at,Span<byte> dest)
        {
            Require(at==7 && dest.Length==3*page-7,"stop at the first local page");
            dest.Fill(3);
            throw new IOException("synthetic source fault");
        }
        output.AsSpan().Fill(9);
        Reject<IOException>(()=>covered.Read(null!,StopBeforeLocal,7,output),"source error before local page");
        Require(!output.AsSpan(0,7*page-7).ContainsAnyExcept((byte)0) && output[7*page-7]==9,"clear only the request");

        using var stop=new CancellationTokenSource();
        source.ReadTrace=(at,_)=>{if(at==2*block)stop.Cancel();};
        void Cancellable(long at,Span<byte> dest)=>view.Read(block+at,dest,stop.Token);
        output.AsSpan().Fill(9);
        Reject<OperationCanceledException>(()=>file.Read(null!,Cancellable,0,output),"cancel in second window");
        Require(!output.AsSpan(0,2*block).ContainsAnyExcept((byte)0) && output[^3..] is [9,9,9] &&
            view.InterruptionReason==null,"cancel clears previous window and leaves the source usable");
        source.ReadTrace=null;
        byte[] pair=[9,9];
        Require(file.Read(null!,Read,0,pair)==2 && pair.AsSpan().SequenceEqual(raw.AsSpan(block,2)),"fresh adjacent request");
        source.ChangeByteForTest(block+page);
        Reject<IOException>(()=>file.Read(null!,Read,2,pair),"change elsewhere in the same verified block");
        Require(pair is [0,0] && view.InterruptionReason!=null,"no cross-request cache");

        using var other=VerifiedSlice.Open(source,raw.Length);
        using var entered=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        source.ReadTrace=(at,_)=>
        {
            if(at!=block)return;
            entered.Set();
            if(!release.Wait(5000))throw new TimeoutException();
        };
        output.AsSpan().Fill(9);
        var pending=Task.Run(()=>Reject<IOException>(()=>file.Read(null!,other.Read,7,output),"interrupt in flight"));
        try
        {
            Require(entered.Wait(5000),"read reached second verified block");
            other.Invalidate(new IOException("synthetic loss"));
            byte[] next=[1,2];
            Reject<IOException>(()=>file.Read(null!,other.Read,0,next),"concurrent reader sees loss");
            Require(next is [0,0],"concurrent reader cleared");
        }
        finally{release.Set();pending.GetAwaiter().GetResult();}
        Require(!output.AsSpan(0,2*block-7).ContainsAnyExcept((byte)0) && output[2*block-7]==9,"interrupted output cleared");
        Console.WriteLine($"PASS  {count-before} workspace range checks, verified MiB aligned 16 -> 1, unaligned 17 -> 2");
    }
}

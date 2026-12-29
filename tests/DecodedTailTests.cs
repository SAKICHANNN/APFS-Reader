using Apfs.Core;
using Apfs.Mount;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void MountedTailCost(string image,char letter)
    {
        var raw=new BufferSource(File.ReadAllBytes(image));
        var c=Open(raw);
        const string file="fork-4.bin";
        var expected=Contents(c,file);
        var output=new byte[expected.Length];
        var entry=c.Find(file)!;
        raw.DataReads=0;
        for(int p=0;p<expected.Length;p+=4096)c.Read(entry,p,output.AsSpan(p,Math.Min(4096,expected.Length-p)));
        long direct=raw.DataReads;
        Require(expected.AsSpan().SequenceEqual(output),"direct small reads");
        using(var mounted=DriveMount.Start(c,letter))
        {
            Array.Clear(output);
            mounted.Check();
            raw.DataReads=0;
            using var read=new FileStream(mounted.Root+file,FileMode.Open,FileAccess.Read,
                FileShare.Read,1,FileOptions.RandomAccess);
            for(int p=0;p<output.Length;p+=4096)read.ReadExactly(output.AsSpan(p,Math.Min(4096,output.Length-p)));
            long requests=raw.DataReads;
            var stats=mounted.Counters;
            Require(output.AsSpan().SequenceEqual(expected) && stats.Errors==0 &&
                requests>0 && requests<=direct/3,"Windows decoder callback efficiency");
            if(stats.Reads>30)Require(stats.DecodedTailBytes>100_000,"actual 4K callbacks consume per-handle tails");
            Console.WriteLine($"PASS  mounted 4 KiB, Windows calls {stats.Reads}, tail bytes {stats.DecodedTailBytes}, source {direct} -> {requests}");
        }
        Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"small read drive released");
    }

    static void TailCases(string image)
    {
        var backend=new BufferSource(File.ReadAllBytes(image));
        var catalog=Open(backend);
        var file=catalog.Find("fork-10.bin")!;
        var other=catalog.Find("fork-4.bin")!;
        var slots=new TailBudget();
        var stats=new MountCounters();
        var known=Contents(catalog,file.Path);
        var h=new DecodedTail(catalog,file,slots,stats);
        long pos=0;
        long Read(long offset,int n,long clock)
        {
            var bytes=new byte[n];
            backend.DataReads=0;
            h.Read(file,offset,bytes,clock);
            Require(known.AsSpan((int)offset,n).SequenceEqual(bytes),"tail bytes");
            return backend.DataReads;
        }
        Require(Read(0,1,0)>0 && slots.Active==1,"tail from first byte");
        Require(Read(1,3297,1)==0 && stats.DecodedTailBytes==3297,"serve consecutive data from same handle");
        Require(Read(3298,54,1000)>0,"expired tail");
        Require(Read(3353,173,1001)>0,"1-byte skip");
        Require(Read(0,11,1001)>0,"rewind");
        using(var otherHandle=new DecodedTail(catalog,file,slots,stats))
        {
            backend.DataReads=0;
            otherHandle.Read(file,11,new byte[17]);
            Require(backend.DataReads>0 && slots.Active==2,"second handle rereads original");
            Reject<IOException>(()=>otherHandle.Read(other,28,new byte[30]),"descriptor mismatch");
        }
        Require(slots.Active==1,"close second handle");
        Require(Read(11,65536+200,1002)>0 && Read(65536+211,639,1003)==0,"cross unit");
        Require(Read(file.Length-1,1,1004)>0 && slots.Active==0,"no unused bytes after EOF");
        Reject<InvalidDataException>(()=>h.Read(file,file.Length,new byte[1]),"tail EOF");
        var random=new Random(12419);
        for(int i=0;i<512;i++)
        {
            if(i%5==0 || pos>=file.Length)pos=random.Next(known.Length);
            int n=random.Next(1,(int)Math.Min(file.Length-pos,80001)+1);
            Read(pos,n,i*224);
            pos+=n;
        }
        h.Dispose();
        Require(slots.Active==0,"close releases tail");
        Reject<ObjectDisposedException>(()=>Read(31,2,1),"closed handle");
        using(var open=new DecodedTail(catalog,file,slots,stats))
        {
            var handles=Enumerable.Range(0,TailBudget.Limit).Select(_=>new DecodedTail(catalog,file,slots,stats)).ToArray();
            Parallel.ForEach(handles,new ParallelOptions{MaxDegreeOfParallelism=4},d=>d.Read(file,0,new byte[1],0));
            Require(slots.Active==TailBudget.Limit,"bounded active tails");
            backend.DataReads=0;
            open.Read(file,0,new byte[1],1);
            long initial=backend.DataReads;
            open.Read(file,1,new byte[1],2);
            Require(slots.Active==TailBudget.Limit && initial>0 && backend.DataReads>initial,"over budget direct read");
            Parallel.ForEach(handles,d=>d.Dispose());
            Require(slots.Active==0,"no slots leaked");
            open.Read(file,0,new byte[1],0);
            backend.DataReads=0;
            string sha=catalog.ComputeHash(file);
            long one=backend.DataReads;
            Require(catalog.ComputeHash(file)==sha && backend.DataReads>one && one>0,
                "verification independent of WinFsp handle");
            Require(slots.Active==1,"owned handle retained");
            catalog.Invalidate(new IOException("模拟断连"));
            Reject<IOException>(()=>open.Read(file,1,new byte[1],2),"revoked cached read");
            Require(slots.Active==0,"fault clears tail");
        }
        Console.WriteLine("PASS  close, sequential, timeout, rewind, unaligned, independent digest, 128-handle limit, disconnect");
    }
}

using Apfs.Reader.Images;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void FreshReadRangeTests(string root)
    {
        const int B=4096,chunk=65536,MiB=1<<20,body=2*MiB+37;
        int start=count,calls=0,blocks=0;
        var scratch=new byte[MiB];
        string Stream(FreshImage image,int size)
        {
            calls=blocks=0;
            using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long allocated=GC.GetAllocatedBytesForCurrentThread();
            long readTicks=0;
            var timer=Stopwatch.StartNew();
            for(long at=0;at<image.Length;at+=size)
            {
                var slice=scratch.AsSpan(0,(int)Math.Min(size,image.Length-at));
                slice.Fill(0xd3);
                long from=Stopwatch.GetTimestamp();
                image.Read(at,slice);
                readTicks+=Stopwatch.GetTimestamp()-from;
                sha.AppendData(slice);
            }
            string result=Convert.ToHexString(sha.GetHashAndReset());
            long extra=GC.GetAllocatedBytesForCurrentThread()-allocated;
            Console.WriteLine($"RANGE  {image.Length>>20} MiB  step={size} calls={calls} chunks={blocks} "+
                $"extra={extra} readMs={readTicks*1000/Stopwatch.Frequency} ms={timer.ElapsedMilliseconds} {result}");
            Require(extra<MiB,"bounded per-pass allocation after the reusable input buffer");
            return result;
        }

        // Model a fully materialized file. Each nonempty overlap with a
        // WorkspaceData page costs one complete verified log read, even when
        // the requested slice covers just one APFS block.
        int Supply(ulong id,long offset,Span<byte> dest)
        {
            if(id!=16 || offset<0 || dest.IsEmpty || offset>body-dest.Length)
                throw new InvalidDataException("provider crossed EOF or requested another file");
            calls++;
            blocks+=((int)(offset%chunk)+dest.Length+chunk-1)/chunk;
            for(int i=0;i<dest.Length;i++)dest[i]=(byte)(1+(offset+i)%251);
            return dest.Length;
        }
        FreshItem[] sample=[NewItem(16,2,"sample.bin",body)];
        using(var image=Fresh(4,sample,Supply))
        {
            string small=Stream(image,B);
            Require(small=="A1EA6035CE3552A804E282460238D2509FF121F0B20B51A3F89A3B7A5912DAF5" &&
                calls==513 && blocks==513,"4 KiB requests preserve independent verification");
            string wide=Stream(image,MiB);
            Require(wide==small && calls==3 && blocks==35,"1 MiB requests span whole file ranges");
            Require(Stream(image,MiB-71)==wide && calls==3 && blocks==35,"unaligned range digest");
        }

        // The fixed 4 MiB profile places file bodies at APFS block 83.
        // Exercise a partial final block, an empty file without an extent,
        // an exactly aligned end, then the following file in the same call.
        const int first=83*B;
        var requests=new List<(ulong File,long At,int Count)>();
        using var cancel=new CancellationTokenSource();
        int fault=0;
        int Adjacent(ulong id,long at,Span<byte> dest)
        {
            requests.Add((id,at,dest.Length));
            dest.Fill((byte)id);
            if(id==18)
            {
                if(fault==1)throw new IOException("provider refused");
                if(fault==2)return dest.Length-1;
                if(fault==3)return dest.Length+1;
                cancel.Token.ThrowIfCancellationRequested();
            }
            return dest.Length;
        }
        FreshItem[] items=[NewItem(16,2,"odd",B+17),NewItem(17,2,"empty",0),
            NewItem(18,2,"exact",chunk),NewItem(19,2,"next",29)];
        using(var image=Fresh(4,items,Adjacent))
        {
            int at=first+B-7;
            var buffer=new byte[B+7+chunk+29+11];
            buffer.AsSpan().Fill(0xcc);
            image.Read(at,buffer);
            Require(requests.SequenceEqual([(16UL,(long)B-7,24),(18UL,0L,chunk),(19UL,0L,29)]) &&
                !buffer.AsSpan(0,24).ContainsAnyExcept((byte)16) &&
                !buffer.AsSpan(24,B-17).ContainsAnyExcept((byte)0) &&
                !buffer.AsSpan(B+7,chunk).ContainsAnyExcept((byte)18) &&
                !buffer.AsSpan(B+7+chunk,29).ContainsAnyExcept((byte)19) &&
                !buffer.AsSpan(^11).ContainsAnyExcept((byte)0),"unaligned, slack, exact and adjacent ranges");

            void Failed<T>(int offset,int problem) where T:Exception
            {
                fault=problem;
                buffer.AsSpan().Fill(0xbb);
                Reject<T>(()=>image.Read(offset,buffer),"failed read "+problem);
                Require(!buffer.AsSpan().ContainsAnyExcept((byte)0),"failure cleared entire destination");
            }
            requests.Clear();
            image.Read(first+2*B,scratch.AsSpan(0,B));
            Failed<IOException>(first+3*B,1);
            Require(requests.SequenceEqual([(18UL,0L,B),(18UL,(long)B,chunk-B)]),"next read cannot mask new faults");
            Failed<EndOfStreamException>(at,2);
            Failed<EndOfStreamException>(at,3);
            cancel.Cancel();
            Failed<OperationCanceledException>(at,0);
            int n=requests.Count;
            image.Read(image.Length,[]);
            Failed<ArgumentOutOfRangeException>(-1,0);
            Reject<ArgumentOutOfRangeException>(()=>image.Read(long.MaxValue,buffer),"offset overflow");
            Require(n==requests.Count,"bounds and zero length avoid the provider");
            image.Dispose();
            Failed<ObjectDisposedException>(at,0);
        }

        // A virtual file with a real extent above UInt32.MaxValue. Only
        // sample its end so memory and the work of the provider stay bounded.
        long length=(4L<<30)+chunk+17;
        long observed=-1;
        int LongRead(ulong id,long offset,Span<byte> dest)
        {
            observed=offset;
            dest.Fill(0x7d);
            return dest.Length;
        }
        using(var image=Fresh(16384,[NewItem(16,2,"large",length)],LongRead))
        {
            var tree=InspectFresh(image);
            tree.Read(tree.Root.Children.Single(),length-43,scratch.AsSpan(0,43));
            Require(observed==length-43 && !scratch.AsSpan(0,43).ContainsAnyExcept((byte)0x7d),
                "preserve logical offsets above 4 GiB");
        }

        using(var blank=Fresh(4,[],(_,_,_)=>throw new InvalidOperationException("blank payload")))
            Require(Stream(blank,MiB)=="8956EE60F9465C172E70F6005E13CBE3B00AE574372477E34620FB45285351FB",
                "original blank volume digest");

        // Exercise the complete logical byte stream, including all free space,
        // without ever allocating the image or creating a host file.
        foreach(int mib in new[]{1024,4096,16384})
        {
            using var image=Fresh(mib,sample,Supply);
            var tree=InspectFresh(image);
            Require(tree.Root.Children.Single().Length==body && image.Length==(long)mib<<20,"large sparse geometry");
            // Golden full-image hashes recorded on d1c2c11 before the free-space fast path.
            var expected=mib switch
            {
                1024=>"1484AD2116B6D4CD56C5477C75FE2F511A197D54C8A4BA437C36DF144130EF41",
                4096=>"DB1187DEDA5CA58402111FB2A692AA6B4DC43493057EA2817464B0E31D3FFE15",
                _=>"33CCB71AB6653FC7E674D745EFC382DBA1854EB6CFFCEB1144EEFEB569C13753"
            };
            Require(Stream(image,MiB)==expected,"full logical SHA-256 "+mib);
            Require(calls==3 && blocks is 33 or 35,"unaligned slice costs at most two repeated chunks");
            var tail=scratch.AsSpan(0,2*B+17);
            tail.Fill(0xa4);
            image.Read(image.UsedBytes-17,tail);
            Require(!tail[17..].ContainsAnyExcept((byte)0),"cross into free suffix");
            tail.Fill(0xa4);
            image.Read(image.Length-tail.Length,tail);
            Require(!tail.ContainsAnyExcept((byte)0),"last unallocated byte");
        }
        Console.WriteLine($"PASS  {count-start} fresh range checks");
    }
}

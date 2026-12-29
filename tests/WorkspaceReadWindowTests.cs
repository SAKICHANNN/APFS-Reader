using System.Diagnostics;
using System.Security.Cryptography;
using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class WindowLog(string path):FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None,1)
    {
        internal int Calls,MaxRequest;
        internal long Bytes,Alter=-1,Fail=-1;
        internal void Reset(){Calls=MaxRequest=0;Bytes=0;}
        public override int Read(Span<byte> buffer)
        {
            long start=Position;
            if(start<=Fail && Fail-start<buffer.Length)throw new IOException("synthetic interrupted read");
            int n=base.Read(buffer);
            if(start<=Alter && Alter-start<n)buffer[(int)(Alter-start)]^=0x40;
            Calls++;
            Bytes+=n;
            MaxRequest=Math.Max(MaxRequest,buffer.Length);
            return n;
        }
    }

    internal static void WorkspaceReadWindows(string root,bool meter=false)
    {
        const int page=65536,window=16*page,physical=17*4096;
        string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","read-window-"+Guid.NewGuid().ToString("N"))).FullName;
        string path=Path.Combine(dir,"synthetic");
        string id=new('D',64);
        byte[] data=new byte[2*window+375];
        new Random(716).NextBytes(data);
        WorkspaceData full,changed;
        byte[] newPage=new byte[page];
        new Random(717).NextBytes(newPage);
        using(var log=new WorkspaceLog(new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1),id,true))
        {
            full=WorkspaceData.Original(0).Write(log,null,0,data);
            log.Commit("original"u8);
            changed=full.Write(log,null,7*page,newPage);
            log.Commit("later"u8);
        }
        string Hash()
        {
            using var f=File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(f));
        }
        string original=Hash();
        byte[] different=data.ToArray();
        newPage.CopyTo(different,7*page);
        int before=count;
        using(var stream=new WindowLog(path))
        using(var log=new WorkspaceLog(stream,id,false))
        using(var prior=log.Earlier(1))
        {
            byte[] output=new byte[window];
            void Read()
            {
                if(full.Read(prior,null,0,output)!=window)throw new IOException("short read");
            }
            if(meter)
            {
                for(int i=0;i<12;i++)Read();
                Require(output.AsSpan().SequenceEqual(data.AsSpan(0,window)),"warm bytes");
                long[] times=new long[128];
                stream.Reset();
                long allocated=GC.GetAllocatedBytesForCurrentThread();
                for(int i=0;i<times.Length;i++)
                {
                    long start=Stopwatch.GetTimestamp();
                    Read();
                    times[i]=Stopwatch.GetTimestamp()-start;
                }
                allocated=GC.GetAllocatedBytesForCurrentThread()-allocated;
                Array.Sort(times);
                double Us(long ticks)=>ticks*1_000_000.0/Stopwatch.Frequency;
                Require(output.AsSpan().SequenceEqual(data.AsSpan(0,window)) &&
                    stream.Bytes==times.Length*16L*physical,"measured bytes and exact transfer size");
                Console.WriteLine(FormattableString.Invariant($"Warm journal 1 MiB x 128. Calls {stream.Calls/times.Length}, max {stream.MaxRequest}, managed bytes {allocated/times.Length}, p50 {Us(times[64]):f1} us, p95 {Us(times[121]):f1} us."));
                return;
            }

            void Check(WorkspaceData file,WorkspaceLog view,int offset,int size,byte[] expected,int calls)
            {
                byte[] dest=new byte[size+8];
                Array.Fill(dest,(byte)87);
                stream.Reset();
                int n=file.Read(view,null,offset,dest.AsSpan(0,size));
                Require(n==Math.Min(size,expected.Length-offset) &&
                    dest.AsSpan(0,n).SequenceEqual(expected.AsSpan(offset,n)) &&
                    !dest.AsSpan(n).ContainsAnyExcept((byte)87),"exact bytes and guard");
                Require(stream.Calls==calls && stream.MaxRequest<=16*physical,
                    $"read calls {stream.Calls}, expected {calls}");
            }
            Check(full,prior,0,window,data,1);
            Check(full,prior,7,window,data,3);
            Check(full,prior,0,2*window+987,data,3);
            Check(changed,log,0,window,different,3);
            Check(changed,log,6*page,4*page,different,3);
            Check(full,prior,page,2*page,data,1);
            Check(full,prior,119,17,data,1);
            Check(full,prior,window-page,2*page,data,1);
            Check(changed,log,window,window,different,1);
            Check(full,prior,0,window,data,1);
            // Contiguous on disk, with a logical gap in the middle.
            var rows=new SortedDictionary<long,WorkspaceChunk>();
            for(int i=0;i<8;i++)rows.Add(i<4?i:i+1,full.PageIndex[i]);
            var sparse=new WorkspaceData(9*page,0,rows);
            var zeros=new byte[9*page];
            data.AsSpan(0,4*page).CopyTo(zeros);
            data.AsSpan(4*page,4*page).CopyTo(zeros.AsSpan(5*page));
            Check(sparse,log,0,zeros.Length,zeros,2);
            var inherited=new WorkspaceData(9*page,9*page,rows);
            stream.Reset();
            int fromSource=0;
            void Fill(long start,Span<byte> target)
            {
                Require(start==4L*page && target.Length==page,"only the inherited middle page");
                fromSource++;
                target.Fill(29);
            }
            zeros.AsSpan(4*page,page).Fill(29);
            Require(inherited.Read(log,Fill,0,output)==zeros.Length && output.AsSpan(0,zeros.Length).SequenceEqual(zeros)
                && fromSource==1 && stream.Calls==2,"separate runs on either side of the inherited range");
            Reject<InvalidDataException>(()=>changed.Read(prior,null,0,output),"no access beyond historic end");
            Require(!output.AsSpan().ContainsAnyExcept((byte)0) && prior.Faulted && !log.Faulted,
                "blocked future data invalidates only the borrowed view");
        }
        using(var stream=new WindowLog(path))
        using(var log=new WorkspaceLog(stream,id,false))
        {
            byte[] refused=new byte[2*page];
            Array.Fill(refused,(byte)42);
            stream.Reset();
            Reject<InvalidDataException>(()=>log.ReadRun([full.PageIndex[1],full.PageIndex[3]],refused),
                "physical gap rejected before reading");
            Require(log.Faulted && stream.Calls==0 && !refused.AsSpan().ContainsAnyExcept((byte)0),
                "discontinuous request made no transfer");
        }
        // Corrupt a later record only after a successful request. A previous
        // read must never be used as evidence for a subsequent request.
        long startOfLast=full.PageIndex[31].Offset;
        foreach(int field in new[]{0,8,16,20,777,4096,16*4096+750,physical-1,-1})
        {
            using var stream=new WindowLog(path);
            using var log=new WorkspaceLog(stream,id,false);
            var output=new byte[2*window+11];
            Require(full.Read(log,null,0,output.AsSpan(0,2*window))==2*window,"before a late read failure");
            output.AsSpan(2*window).Fill(17);
            if(field==-1)stream.Fail=startOfLast;
            else stream.Alter=startOfLast+field;
            void ReadAgain()=>full.Read(log,null,0,output.AsSpan(0,2*window));
            if(field==-1)Reject<IOException>(ReadAgain,"interruption");
            else Reject<InvalidDataException>(ReadAgain,"bad tag, address, length, digest, payload or padding");
            Require(log.Faulted && !output.AsSpan(0,2*window).ContainsAnyExcept((byte)0) &&
                !output.AsSpan(2*window).ContainsAnyExcept((byte)17),"late error clears all requested output");
        }
        Require(Hash()==original,"input unchanged");
        Console.WriteLine($"PASS {count-before} local journal window checks");
    }
}

using System.Diagnostics;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Count calls at the unbuffered FileStream API boundary. A call need not
    // correspond to one device I/O, and a short read is always allowed.
    sealed class JournalIoFile(string path,FileMode mode):
        FileStream(path,mode,FileAccess.ReadWrite,FileShare.None,1)
    {
        internal int Reads,Writes,Barriers;
        internal long? StopAt,WrongByte;
        internal int Limit=int.MaxValue;
        public override int Read(Span<byte> data)
        {
            Reads++;
            long start=Position;
            int n=base.Read(data[..Math.Min(Limit,data.Length)]);
            if(WrongByte is {} at && at>=start && at<start+n)data[(int)(at-start)]^=1;
            return n;
        }
        public override void Write(ReadOnlySpan<byte> data)
        {
            Writes++;
            if(StopAt is {} end && Position+data.Length>end)
            {
                base.Write(data[..checked((int)(end-Position))]);
                throw new IOException("interrupted test append");
            }
            base.Write(data);
        }
        public override void Flush(bool flushToDisk)
        {
            if(flushToDisk)Barriers++;
            base.Flush(flushToDisk);
        }
    }

    static partial class CycleCases
    {
        internal static string NewJournalTestFolder(string root)
        {
            string folder=Path.Combine(root,"journal-io-"+Guid.NewGuid().ToString("N"));
            Require(CreateCycleDirectory(folder,0),"create a new journal directory");
            return folder;
        }
    }

    internal static void JournalIo()
    {
        string root=Environment.CurrentDirectory;
        Require(DriverLabLocation.Allowed(root,dedicated:true),"private journal tests only");
        using var scratch=new InputPath(Path.Combine(root,"artifacts","scratch"));
        string folder=CycleCases.NewJournalTestFolder(scratch.Folder);
        using var pin=new InputPath(folder);
        Console.WriteLine("JOURNAL  "+Path.GetFileName(folder));
        string id=string.Concat(Enumerable.Repeat("A5",32));
        static byte[] Data(int n,int salt)
        {
            byte[] bytes=new byte[n];
            for(int i=0;i<n;i++)bytes[i]=unchecked((byte)(i*17+i/128*9+salt*31+5));
            return bytes;
        }

        // Independent 4072-byte body framing with 36 bytes per chunk header.
        // Exercise the one-page and 16-page transitions and a 35-page manifest.
        int[] sizes=[1,4036,4037,65115,65116,65117,65535,65536];
        const string expected="5015F6B1CBB3509CFEAFD6DFFAF61E560BA5CE647A34DB47EEF4E9D7AE94D1FB";
        var chunks=new WorkspaceChunk[sizes.Length];
        byte[] meta=Data(4072*34+1,17);
        string vector=Path.Combine(folder,"framing.bin");
        using(var f=new JournalIoFile(vector,FileMode.CreateNew))
        using(var log=new WorkspaceLog(f,id,true))
        {
            log.StartFingerprint();
            for(int k=0;k<sizes.Length;k++)chunks[k]=log.Append(Data(sizes[k],k));
            Require(log.Fingerprint==null,"unsealed writes have no ready fingerprint");
            log.Commit(meta);
            Require(log.FileBytes==507904 && log.Fingerprint==expected && f.Barriers==3,
                "canonical record bytes and both commit barriers");
            log.VerifyCommitted(expectedFingerprint:expected);
            f.Position=0;
            Require(Convert.ToHexString(SHA256.HashData(f))==expected,"independent whole-file digest");
            Console.WriteLine($"FORMAT  {f.Length}  {expected}");
        }
        using(var f=new JournalIoFile(vector,FileMode.Open){Limit=337})
        using(var log=new WorkspaceLog(f,id,false))
        {
            Require(log.Generation==1 && log.RecoveredTailBytes==0 && meta.AsSpan().SequenceEqual(log.Metadata),
                "reopen all records with short reads");
            for(int k=0;k<sizes.Length;k++)
            {
                byte[] actual=new byte[sizes[k]];
                log.Read(chunks[k],actual);
                Require(actual.AsSpan().SequenceEqual(Data(sizes[k],k)),"short reads preserve every byte");
            }
        }

        using(var f=new JournalIoFile(vector,FileMode.Open))
        using(var log=new WorkspaceLog(f,id.ToLowerInvariant(),false))
        {
            var lower=chunks[^1] with{Sha256=chunks[^1].Sha256.ToLowerInvariant()};
            byte[] actual=new byte[lower.Length];
            log.Read(lower,actual);
            Require(actual.AsSpan().SequenceEqual(Data(sizes[^1],sizes.Length-1)),"lowercase hexadecimal input");
        }
        foreach(string bad in new[]{new string('A',63),new string('a',65),new string('A',63)+"z",
            new string('B',63)+" ",new string('0',63)+"６",new string('0',64)})
        {
            using var f=new JournalIoFile(vector,FileMode.Open);
            using var log=new WorkspaceLog(f,id,false);
            var changed=chunks[^1] with{Sha256=bad};
            byte[] actual=new byte[changed.Length];
            Array.Fill(actual,(byte)0x5a);
            Reject<InvalidDataException>(()=>log.Read(changed,actual),"invalid or foreign block digest rejected");
            Require(log.Faulted && !actual.AsSpan().ContainsAnyExcept((byte)0),"zero failed digest output");
        }

        byte[] payload=Data(65536,23),readback=new byte[payload.Length];
        foreach(int cut in new[]{65535,65536,65537,69631})
        {
            string path=Path.Combine(folder,$"cut-{cut}.bin");
            using(var f=new JournalIoFile(path,FileMode.CreateNew))
            using(var log=new WorkspaceLog(f,id,true))
            {
                log.StartFingerprint();
                log.Commit("v1"u8);
                f.StopAt=f.Length+cut;
                Reject<IOException>(()=>log.Append(payload),"failure around former split point");
                Require(log.Faulted && log.Fingerprint==null && f.Length==f.StopAt && f.Barriers==3,
                    "no acknowledgement after interrupted chunk");
            }
            WorkspaceChunk resumed;
            using(var f=new JournalIoFile(path,FileMode.Open))
            using(var log=new WorkspaceLog(f,id,false))
            {
                Require(log.RecoveredTailBytes==cut && log.Generation==1 && "v1"u8.SequenceEqual(log.Metadata),
                    "preserve committed prefix");
                long tail=f.Length;
                resumed=log.Append(payload);
                Require(resumed.Offset>=tail,"do not reuse interrupted bytes");
                log.Commit("v2"u8);
                Require(f.Barriers==2,"recovery barriers");
            }
            using(var f=new JournalIoFile(path,FileMode.Open))
            using(var log=new WorkspaceLog(f,id,false))
            {
                log.Read(resumed,readback);
                Require(readback.AsSpan().SequenceEqual(payload) && log.Generation==2 &&
                    log.RecoveredTailBytes==0 && "v2"u8.SequenceEqual(log.Metadata),"recovered chunk");
                f.WrongByte=resumed.Offset+16*4096+16;
                Reject<InvalidDataException>(()=>log.Read(resumed,readback),"last page modification");
                Require(log.Faulted && !readback.AsSpan().ContainsAnyExcept((byte)0),"no partial bytes on damage");
            }
        }

        const int blocks=256,passes=4;
        string batch=Path.Combine(folder,"batch.bin");
        using var file=new JournalIoFile(batch,FileMode.CreateNew);
        using var active=new WorkspaceLog(file,id,true);
        var parts=new WorkspaceChunk[blocks];
        file.Writes=0;
        long start=Stopwatch.GetTimestamp();
        for(int i=0;i<blocks;i++)
        {
            payload[0]=(byte)i;
            parts[i]=active.Append(payload);
        }
        var appended=Stopwatch.GetElapsedTime(start);
        int calls=file.Writes;
        active.Commit(meta);
        Require(file.Barriers==3 && active.Generation==1,"two barriers per transaction");
        file.Reads=0;
        start=Stopwatch.GetTimestamp();
        long allocated=GC.GetAllocatedBytesForCurrentThread();
        for(int pass=0;pass<passes;pass++)
        for(int i=0;i<blocks;i++)
        {
            payload[0]=(byte)i;
            active.Read(parts[i],readback);
            Require(readback.AsSpan().SequenceEqual(payload),"whole block after commit");
        }
        allocated=GC.GetAllocatedBytesForCurrentThread()-allocated;
        var read=Stopwatch.GetElapsedTime(start);
        Console.WriteLine($"IO  append {blocks} calls {calls} ms {appended.TotalMilliseconds:F2}  "+
            $"read {blocks*passes} calls {file.Reads} ms {read.TotalMilliseconds:F2} allocated {allocated}");
        Require(calls==blocks && file.Reads==blocks*passes,"single stream call for a complete journal block");
        Console.WriteLine("PASS  journal bytes, short reads, interruption, recovery, corruption and call counts");
    }
}

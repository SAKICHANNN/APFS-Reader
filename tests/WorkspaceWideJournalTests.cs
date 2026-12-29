using System.IO.Pipes;
using System.Security.Cryptography;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Tests;

internal static partial class Suite
{
    // WorkspaceLog requires a FileStream for locking and flush semantics.
    // Read only the supplied bytes, never the private pipe handle.
    sealed class FrozenJournal(SafeFileHandle handle,byte[] bytes,int length):FileStream(handle,FileAccess.Read,1,false)
    {
        readonly MemoryStream data=new(bytes,0,length,false);
        public override bool CanSeek=>true;
        public override long Position {get=>data.Position;set=>data.Position=value;}
        public override long Length=>data.Length;
        public override int Read(Span<byte> destination)=>data.Read(destination);
    }

    static void WideJournalChecks(byte[] narrow,byte[] wide)
    {
        using var pipe=new AnonymousPipeServerStream(PipeDirection.Out);
        SafeFileHandle Borrow()=>new(pipe.SafePipeHandle.DangerousGetHandle(),ownsHandle:false);
        string source=new('8',64);
        static byte[] Capture(ContinuationFile file)
        {
            byte[] bytes=new byte[checked((int)file.Length)];
            file.Position=0;
            file.ReadExactly(bytes.AsSpan());
            return bytes;
        }
        WorkspaceLog Read(byte[] saved,int? length=null)=>
            new(new FrozenJournal(Borrow(),saved,length??saved.Length),source,false);
        foreach(bool wideFirst in new[]{false,true})
        {
            var first=wideFirst?wide:narrow;
            var next=wideFirst?narrow:wide;
            using var file=new ContinuationFile(Borrow());
            using var log=new WorkspaceLog(file,source,true);
            log.StartFingerprint();
            var damaged=wide.ToArray();
            damaged[^1]^=1;
            Reject<InvalidDataException>(()=>log.Commit(damaged),"damaged wide input before append");
            Require(log.Generation==0 && log.FileBytes==4096 && !log.Faulted,"unchanged after invalid input");
            log.Commit(first);
            long one=log.FileBytes;
            log.Commit(next);
            long two=log.FileBytes;
            Require(two-one==8192 && log.Metadata!.AsSpan().SequenceEqual(next),"cross-boundary delta");
            log.VerifyCommitted(default,log.Fingerprint);
            log.Commit(first);
            var saved=Capture(file);
            Require(saved.AsSpan((int)one-8,8).SequenceEqual("COMMIT01"u8) &&
                saved.AsSpan((int)two-8,8).SequenceEqual("COMMIT02"u8) &&
                saved.AsSpan(^8).SequenceEqual("COMMIT02"u8),"full and delta seals");
            using var input=new FrozenJournal(Borrow(),saved,saved.Length);
            using var cold=new WorkspaceLog(input,source,false);
            Require(cold.Generation==3 && cold.Metadata!.AsSpan().SequenceEqual(first),"cold final version");
            for(int i=1;i<=2;i++)
            {
                using var earlier=cold.Earlier(i);
                var scan=WorkspaceRecovery.Scan(input,cold,saved.Length,default,null,earlier);
                int keep=checked((int)(i==1?one:two));
                Require(scan.Original==log.Fingerprint &&
                    scan.Prefix==Convert.ToHexString(SHA256.HashData(saved.AsSpan(0,keep))) &&
                    earlier.FileBytes==keep && earlier.Metadata!.AsSpan().SequenceEqual(i==1?first:next),
                    "full record scan and selected earlier image "+i);
            }
            using(var partial=Read(saved,saved.Length-1))
                Require(partial.Generation==2 && partial.RecoveredTailBytes==saved.Length-1-two &&
                    partial.Metadata!.AsSpan().SequenceEqual(next),"interrupted last seal");
            byte[] bad=saved.ToArray();
            bad[^1]^=1;
            Reject<InvalidDataException>(()=>Read(bad),"damaged complete seal");
            bad=saved.ToArray();
            bad[4096+16+7]^=1;
            Reject<InvalidDataException>(()=>Read(bad),"changed checkpoint marker");
        }

        foreach(int phase in new[]{1,2})
        {
            using var file=new ContinuationFile(Borrow());
            using var log=new WorkspaceLog(file,source,true);
            log.StartFingerprint();
            log.Commit(narrow);
            long end=log.FileBytes;
            int flushes=0;
            file.Barrier=()=>{if(++flushes==phase)throw new IOException("Simulated interrupted flush.");};
            Reject<IOException>(()=>log.Commit(wide),"failed wide barrier "+phase);
            Require(log.Faulted && log.Fingerprint==null && log.Generation==1 &&
                log.Metadata!.AsSpan().SequenceEqual(narrow),"no acknowledgement on either barrier failure");
            using var replay=Read(Capture(file));
            Require(replay.Generation==phase && replay.RecoveredTailBytes==(phase==1?file.Length-end:0) &&
                replay.Metadata!.AsSpan().SequenceEqual(phase==1?narrow:wide),
                "only the seal establishes what survived");
        }
        Console.WriteLine("PASS  wide journal transitions, cold replay, prefix scans and two failed flushes");
    }
}

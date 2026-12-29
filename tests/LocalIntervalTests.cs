using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.Cryptography;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Isolate seal ordering from the append profile. The same canonical
    // wide table allows every direct delta to fit in a single record page.
    public static void LocalIntervals()
    {
        const int page=4096,step=2*page,n=32768;
        const ulong first=1UL<<63;
        const string id="8888888888888888888888888888888888888888888888888888888888888888";
        using var pipe=new AnonymousPipeServerStream(PipeDirection.Out);
        SafeFileHandle Borrow()=>new(pipe.SafePipeHandle.DangerousGetHandle(),ownsHandle:false);
        using var image=Fresh(4,[],static (_,_,_)=>throw new InvalidOperationException());
        var source=InspectFresh(image);
        string stem=new('図',141);
        var names=Enumerable.Range(0,n).Select(i=>new WorkspaceName(first+(ulong)i,1,
            stem+i.ToString("D6"),false,false)).ToArray();
        var rows=names.Select(r=>new WorkspaceContent(r.Key,WorkspaceTree.Archive,1,2,3,4,WorkspaceData.Original(0))).ToArray();
        var table=new WorkspaceManifest(first+n,names,rows);
        var reference=table.Encode();
        Require(WorkspaceManifest.IsWide(reference),"interval profile needs a wide table");

        static byte[] Capture(ContinuationFile file)
        {
            byte[] buffer=new byte[checked((int)file.Length)];
            file.Position=0;
            file.ReadExactly(buffer.AsSpan());
            return buffer;
        }
        WorkspaceLog Read(byte[] buffer,int? end=null)=>
            new(new FrozenJournal(Borrow(),buffer,end??buffer.Length),id,false);
        void Commit(WorkspaceLog log)=>new WorkspaceLog.Pending(log,table,reference.Length,true).Publish(source);

        byte[] saved;
        int start,boundary,last;
        using(var stream=new ContinuationFile(Borrow()))
        using(var log=new WorkspaceLog(stream,id,true))
        {
            Commit(log);
            start=checked((int)log.FileBytes);
            for(int i=0;i<WorkspaceDelta.MaxRun;i++)Commit(log);
            boundary=checked((int)log.FileBytes);
            Require(boundary==start+step*64,"original 64 direct deltas");
            for(int i=WorkspaceDelta.MaxRun;i<WorkspaceDelta.MaxWideRun;i++)Commit(log);
            last=checked((int)log.FileBytes);
            Require(last==start+step*512,"bounded extended delta run");
            Commit(log);
            saved=Capture(stream);
            Require(saved.Length-last==start-page && saved.AsSpan(^8).SequenceEqual("COMMIT01"u8),
                "full checkpoint after the extended run");
            for(int at=start+step;at<=last;at+=step)
                Require(saved.AsSpan(at-8,8).SequenceEqual(at<=boundary?"COMMIT02"u8:"COMMIT04"u8),
                    "expected direct seal at "+at);
        }

        using(var input=new FrozenJournal(Borrow(),saved,saved.Length))
        using(var cold=new WorkspaceLog(input,id,false))
        {
            Require(cold.Generation==514 && cold.Metadata!.AsSpan().SequenceEqual(reference),"cold new checkpoint");
            foreach(int count in new[]{64,65,512})
            {
                int end=start+step*count;
                using var earlier=cold.Earlier(count+1);
                var scan=WorkspaceRecovery.Scan(input,cold,saved.Length,default,null,earlier);
                Require(earlier.Metadata!.AsSpan().SequenceEqual(reference) && earlier.FileBytes==end &&
                    scan.Prefix==Convert.ToHexString(SHA256.HashData(saved.AsSpan(0,end))) &&
                    scan.Original==Convert.ToHexString(SHA256.HashData(saved)),"earlier interval "+count);
            }
        }
        using(var truncated=Read(saved,boundary+step-1))
            Require(truncated.Generation==65 && truncated.RecoveredTailBytes==step-1 &&
                truncated.Metadata!.AsSpan().SequenceEqual(reference),"truncated first extended seal");

        // Exercise a real reopen before continuing, including each flush
        // boundary. The failing writer never reports success. The reader
        // can only accept a complete, verified seal.
        foreach(int fail in new[]{0,1,2})
        {
            using var file=new ContinuationFile(Borrow());
            file.Write(saved.AsSpan(0,boundary));
            using var log=new WorkspaceLog(file,id,false);
            int flushes=0;
            log.StartFingerprint();
            file.Barrier=()=>{if(++flushes==fail)throw new IOException("Simulated interrupted flush.");};
            if(fail==0)
            {
                Commit(log);
                Require(flushes==2 && log.Generation==66 && Capture(file).AsSpan().SequenceEqual(saved.AsSpan(0,boundary+step)),
                    "resuming after the 64th delta is deterministic");
            }
            else
            {
                Reject<IOException>(()=>Commit(log),"interval barrier "+fail);
                Require(log.Faulted && log.Generation==65 && log.Fingerprint==null,"no acknowledgement at barrier "+fail);
            }
            using var replay=Read(Capture(file));
            Require(replay.Generation==(fail==1?65:66) && replay.RecoveredTailBytes==(fail==1?page:0) &&
                replay.Metadata!.AsSpan().SequenceEqual(reference),"replay interval barrier "+fail);
        }

        // A raw journal publisher or a return to an earlier manifest
        // cannot opt in just because its basis happened to be large.
        foreach(bool raw in new[]{false,true})
        {
            using var file=new ContinuationFile(Borrow());
            file.Write(saved.AsSpan(0,boundary));
            using var log=new WorkspaceLog(file,id,false);
            var earlier=new WorkspaceManifest(first+n,names[..^256],rows[..^256]);
            byte[] target=raw?reference:earlier.Encode();
            if(raw)log.Commit(target);
            else
            {
                Require(!WorkspaceManifest.IsWide(target),"narrow transition vector");
                new WorkspaceLog.Pending(log,earlier,target.Length,true).Publish(source);
            }
            var result=Capture(file);
            using var replay=Read(result);
            Require(result.AsSpan(^8).SequenceEqual("COMMIT01"u8) && replay.Generation==66 &&
                replay.Metadata!.AsSpan().SequenceEqual(target),"no extended interval on fallback");
        }

        void RejectLog(byte[] bytes,string reason)=>Reject<InvalidDataException>(()=>
        {
            using var unexpected=Read(bytes);
        },reason);
        static void Tag(Span<byte> seal,ReadOnlySpan<byte> tag)
        {
            tag.CopyTo(seal);
            tag.CopyTo(seal[^8..]);
            SHA256.HashData(seal[..^40],seal[^40..^8]);
        }
        // Recompute the test page digest so that the ordering rules,
        // rather than a stale outer checksum, must reject these inputs.
        var early=saved[..boundary];
        Tag(early.AsSpan(^page),"COMMIT04"u8);
        RejectLog(early,"extended seal before 64 ordinary deltas");
        var missing=saved[..(boundary+step)];
        Tag(missing.AsSpan(^page),"COMMIT02"u8);
        RejectLog(missing,"65 original deltas still refused");
        var mixed=saved[..(boundary+step*2)];
        Tag(mixed.AsSpan(^page),"COMMIT02"u8);
        RejectLog(mixed,"interleaved ordinary and extended deltas");
        var shortTable=saved[..(boundary+step)];
        BinaryPrimitives.WriteInt32LittleEndian(shortTable.AsSpan(^page)[108..],WorkspaceDelta.WideThreshold);
        Tag(shortTable.AsSpan(^page),"COMMIT04"u8);
        RejectLog(shortTable,"extension cannot target a short table");
        var extra=saved[..(last+step)];
        saved.AsSpan(last-step,step).CopyTo(extra.AsSpan(last));
        BinaryPrimitives.WriteInt64LittleEndian(extra.AsSpan(last+8),last);
        var seal=extra.AsSpan(^page);
        BinaryPrimitives.WriteInt64LittleEndian(seal[8..],last+page);
        BinaryPrimitives.WriteInt64LittleEndian(seal[16..],514);
        BinaryPrimitives.WriteInt64LittleEndian(seal[24..],last-page);
        saved.AsSpan(last-40,32).CopyTo(seal[32..]);
        Tag(seal,"COMMIT04"u8);
        RejectLog(extra,"513th direct delta refused");
        var damage=saved[..(boundary+step)];
        damage[boundary+16]^=1;
        RejectLog(damage,"payload damage never rolls back");
        damage=saved[..(boundary+step)];
        damage[^1]^=1;
        RejectLog(damage,"complete damaged seal never rolls back");
        Console.WriteLine("PASS  direct intervals 64, 65, 512, checkpoint 513, earlier scans, failed barriers and malformed sequences");
    }
}

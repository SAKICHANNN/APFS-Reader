using System.Security.Cryptography;
using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceHistoryTests(string root)
    {
        int before=count;
        string id=new('B',64);
        string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","history-"+Guid.NewGuid().ToString("N"))).FullName;
        string path=Path.Combine(dir,"source.bin");
        static FileStream Open(string name)=>new(name,FileMode.Open,FileAccess.Read,FileShare.None);
        static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        var rng=new Random(809);
        byte[] first=new byte[15360],a=new byte[65536],b=new byte[1315];
        rng.NextBytes(first);
        rng.NextBytes(a);
        rng.NextBytes(b);
        var second=first.ToArray();
        second[5000]++;
        WorkspaceChunk old,newer;
        int end1,end2;
        using(var log=new WorkspaceLog(new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None),id,true))
        {
            old=log.Append(a);
            log.Commit(first);
            end1=checked((int)log.FileBytes);
            newer=log.Append(b);
            log.Commit(second);
            end2=checked((int)log.FileBytes);
            log.Commit("current"u8);
            Reject<InvalidOperationException>(()=>log.Earlier(2),"writable journal cannot provide history");
        }

        byte[] original=File.ReadAllBytes(path);
        Require(original.AsSpan(end2-4096,8).SequenceEqual("COMMIT02"u8),"fixture uses a delta");
        using(var handle=Open(path))
        using(var log=new WorkspaceLog(handle,id,false))
        {
            Require(log.Owns(handle) && log.Generation==3,"current generation");
            foreach(long invalid in new[]{long.MinValue,-1L,0,3,4,long.MaxValue})
                Reject<ArgumentOutOfRangeException>(()=>log.Earlier(invalid),"earlier generation range");
            Reject<OperationCanceledException>(()=>log.Earlier(1,new CancellationToken(true)),"selection cancelled");
            log.StartFingerprint();
            using var one=log.Earlier(1);
            using var two=log.Earlier(2);
            Require(!one.Owns(handle) && one.IsEarlierViewOf(log) && !one.IsEarlierViewOf(two) &&
                two.IsEarlierViewOf(log) && !log.IsEarlierViewOf(one),"borrowed views have one specific owner");
            Reject<InvalidOperationException>(()=>two.Earlier(1),"no nested prefix selection");
            void Check(WorkspaceLog view,long number,int length,ReadOnlySpan<byte> expected)
            {
                Require(view.Generation==number && view.FileBytes==length && view.RecoveredTailBytes==0 &&
                    view.Metadata.AsSpan().SequenceEqual(expected),"metadata at "+number);
                view.StartFingerprint();
                string fingerprint=Hash(original.AsSpan(0,length));
                Require(view.Fingerprint==fingerprint,"exact prefix fingerprint at "+number);
                view.VerifyCommitted(default,fingerprint);
            }
            Check(one,1,end1,first);
            Check(two,2,end2,second);
            Check(log,3,original.Length,"current"u8);
            static void Exercise(WorkspaceLog view,WorkspaceChunk chunk,byte[] expected)
            {
                byte[] actual=new byte[chunk.Length];
                for(int i=0;i<80;++i)
                {
                    view.Read(chunk,actual);
                    if(!actual.AsSpan().SequenceEqual(expected))throw new IOException("Shared position changed.");
                }
            }
            Parallel.Invoke(()=>Exercise(one,old,a),()=>Exercise(two,newer,b),()=>Exercise(log,old,a));
            byte[] blocked=b.ToArray();
            Reject<InvalidDataException>(()=>one.Read(newer,blocked),"later block not visible");
            Require(one.Faulted && !two.Faulted && !log.Faulted && !blocked.AsSpan().ContainsAnyExcept((byte)0),
                "cross-version read clears output and isolates failure");
            using(var noWrite=log.Earlier(1))
                Reject<InvalidOperationException>(()=>noWrite.Append(b),"cannot append through prefix");
            using(var noCommit=log.Earlier(2))
                Reject<InvalidOperationException>(()=>noCommit.Commit(b),"cannot commit through prefix");
            using(var wrong=log.Earlier(1))
            {
                wrong.StartFingerprint();
                Reject<InvalidDataException>(()=>wrong.VerifyCommitted(default,Hash(original)),"later fingerprint refused");
            }
            log.VerifyCommitted(default,Hash(original));
            log.Dispose();
            Require(two.Faulted && two.FailureObserved && two.Fingerprint==null,"owner closed");
            Reject<IOException>(()=>two.Read(newer,blocked),"view does not outlive owner");
        }
        Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(original),"reading history preserves every byte");

        WorkspaceLog Variant(string name,ReadOnlySpan<byte> bytes)
        {
            string copy=Path.Combine(dir,name);
            using(var output=new FileStream(copy,FileMode.CreateNew,FileAccess.Write,FileShare.None))output.Write(bytes);
            return new WorkspaceLog(Open(copy),id,false);
        }
        using(var header=Variant("empty",original.AsSpan(0,4096)))
            Reject<ArgumentOutOfRangeException>(()=>header.Earlier(1),"header is not an earlier version");
        using(var torn=Variant("interrupted",original.AsSpan(0,original.Length-10)))
            Reject<InvalidOperationException>(()=>torn.Earlier(1),"uncommitted tail must use interrupted recovery");
        var broken=original.ToArray();
        broken[end2-8192+18]^=1;
        using(var log=Variant("changed-delta",broken))
        {
            Require(log.Metadata.AsSpan().SequenceEqual("current"u8),"new full checkpoint still readable");
            Reject<InvalidDataException>(()=>log.Earlier(2),"damaged earlier delta refused");
        }
        broken=original.ToArray();
        broken[end1-8192+18]^=1;
        using(var log=Variant("changed-base",broken))
        {
            Reject<InvalidDataException>(()=>log.Earlier(1),"damaged earlier checkpoint refused");
            Reject<InvalidDataException>(()=>log.Earlier(2),"damaged delta base refused");
        }
        Console.WriteLine($"WORKSPACE HISTORY  {count-before} checks");
    }
}

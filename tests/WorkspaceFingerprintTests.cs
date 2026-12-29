using System.Security.Cryptography;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class FingerprintFile(string path):FileStream(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None,1)
    {
        internal long Scanned;
        internal Action? OnRead,OnWrite,OnBarrier;
        public override int Read(Span<byte> data)
        {
            int n=base.Read(data);
            Scanned+=n;
            OnRead?.Invoke();
            return n;
        }
        public override void Write(ReadOnlySpan<byte> data)
        {
            OnWrite?.Invoke();
            base.Write(data);
            OnWrite?.Invoke();
        }
        public override void Flush(bool flushToDisk)
        {
            if(flushToDisk)OnBarrier?.Invoke();
            base.Flush(flushToDisk);
        }
    }

    public static void WorkspaceFingerprintTests(string root)
    {
        const int page=4096;
        string id=new('b',64);
        string dir=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch",
            "fingerprint-"+Guid.NewGuid().ToString("N")))).FullName;
        string Sample(string name,ReadOnlySpan<byte> bytes=default)
        {
            string path=Path.Combine(dir,name);
            using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(bytes);
            return path;
        }
        static string Raw(FileStream f)
        {
            long saved=f.Position;
            try{f.Position=0;return Convert.ToHexString(SHA256.HashData(f));}
            finally{f.Position=saved;}
        }
        void Compare(WorkspaceLog log,FileStream f,string message)
        {
            var digest=log.Fingerprint;
            Require(digest!=null && digest==log.Fingerprint && digest==Raw(f) &&
                digest==WorkspaceReceipt.Capture(log,f,id).Sha256,message);
        }

        var path=Sample("history");
        var file=new FingerprintFile(path);
        var active=new WorkspaceLog(file,id,true);
        WorkspaceChunk live=default;
        using(active)
        {
            Require(active.Fingerprint==null,"disabled by default");
            file.Position=71;
            file.Scanned=0;
            active.StartFingerprint();
            active.StartFingerprint();
            Require(file.Scanned==page && file.Position==71,"enable once, retain position");
            Compare(active,file,"initial header");
            int observed=0,barriers=0;
            file.OnWrite=()=>{observed++;Require(active.Fingerprint==null,"hide during physical write");};
            file.OnBarrier=()=>{barriers++;Require(active.Fingerprint==null,"hide before durability barriers");};
            var data=new byte[65536];
            var meta=new byte[11001];
            var random=new Random(184);
            random.NextBytes(data);random.NextBytes(meta);
            file.Scanned=0;
            for(int i=0;i<18;i++)
            {
                data[0]=(byte)i;
                live=active.Append(data);
                Require(active.Fingerprint==null,"no receipt for uncommitted data");
            }
            active.Commit(meta);
            Require(observed>0 && barriers==2 && file.Scanned==0,"no read-back or rescans during append");
            file.OnWrite=file.OnBarrier=null;
            Compare(active,file,"multiple data batches plus full checkpoint");
            for(int i=1;i<=WorkspaceDelta.MaxRun+2;i++)
            {
                meta[i]++;
                file.Scanned=0;
                active.Commit(meta);
                var digest=active.Fingerprint;
                Require(digest!=null && digest==active.Fingerprint && file.Scanned==0,"non-destructive constant-size query");
                if(i==1 || i>=WorkspaceDelta.MaxRun)Compare(active,file,"delta and periodic checkpoint "+i);
            }
        }
        Require(active.Fingerprint==null && !file.CanRead,"dispose closes hash and file");
        byte[] history=File.ReadAllBytes(path);
        Require(history.AsSpan(^8).SequenceEqual("COMMIT02"u8),"history ends with direct delta");
        using(var f=new FingerprintFile(path))
        using(var log=new WorkspaceLog(f,id,false))
        {
            f.Position=37;
            f.Scanned=0;
            Reject<OperationCanceledException>(()=>log.StartFingerprint(new(true)),"early cancellation");
            Require(f.Scanned==0 && f.Position==37 && log.Fingerprint==null,"cancel before scan");
            using var stop=new CancellationTokenSource();
            f.OnRead=stop.Cancel;
            Reject<OperationCanceledException>(()=>log.StartFingerprint(stop.Token),"mid-scan cancellation");
            Require(f.Scanned>0 && f.Scanned<history.Length && f.Position==37 && !log.Faulted &&
                log.Fingerprint==null,"discard partial hash and restore cursor");
            f.OnRead=null;
            f.Scanned=0;
            log.StartFingerprint();
            Require(f.Scanned==history.Length && f.Position==37 && log.Fingerprint==Convert.ToHexString(SHA256.HashData(history)),
                "one sequential full pass after reopen");
            long read=f.Scanned;
            log.StartFingerprint();
            log.Commit([9]);
            Require(log.Fingerprint!=null && f.Scanned==read,"repeat start and another commit never rescan");
            Compare(log,f,"continued append after reopening a delta");
        }

        // 从完整封签后的不同中断位置恢复。补零区和隔离页必须逐字节计入最终结果。
        string seed=Sample("small");
        using(var log=new WorkspaceLog(new WorkspaceFile(seed),id,true)){log.Commit([1]);log.Commit([2]);}
        byte[] two=File.ReadAllBytes(seed);
        foreach(int tail in new[]{1,7,page-1,page,page+1,2*page-1})
        {
            byte[] prefix=two[..(3*page+tail)];
            string cut=Sample("tail-"+tail,prefix);
            string? current;
            using(var f=new WorkspaceFile(cut))
            using(var log=new WorkspaceLog(f,id,false))
            {
                log.StartFingerprint();
                Require(log.Fingerprint==null && log.RecoveredTailBytes==tail,"recovered but not committed");
                if(tail%2==0)log.Append([1,2]);
                log.Commit([3]);
                current=log.Fingerprint;
                Require(current!=null && current==Raw(f),"alignment and isolated tail included "+tail);
            }
            Require(File.ReadAllBytes(cut).AsSpan(0,prefix.Length).SequenceEqual(prefix),"tail unchanged");
            using var reopened=new WorkspaceFile(cut);
            using var restored=new WorkspaceLog(reopened,id,false);
            Require(WorkspaceReceipt.Capture(restored,reopened,id).Sha256==current,"offline receipt for resumed history");
        }
        using(var f=new WorkspaceFile(Sample("late-enable")))
        using(var log=new WorkspaceLog(f,id,true))
        {
            log.Append([1]);
            log.StartFingerprint();
            Require(log.Fingerprint==null,"start after append hides tentative state");
            log.Commit([2]);
            Compare(log,f,"previous orphan block included after commit");
        }

        foreach(int phase in new[]{0,1,2})
        {
            string failed=Sample("failed-"+phase,two);
            using var f=new WorkspaceFile(failed);
            using var log=new WorkspaceLog(f,id,false);
            log.StartFingerprint();
            Require(log.Fingerprint!=null,"healthy prior state");
            if(phase==0)f.PartialWrite=11;
            else f.FailingFlush=phase;
            Reject<IOException>(()=>log.Commit([3]),"partial write or uncertain flush");
            Require(log.Generation==2 && log.Faulted && log.Fingerprint==null,"no receipt for uncertain write "+phase);
        }
        using(var f=new WorkspaceFile(path))
        using(var log=new WorkspaceLog(f,id,false))
        {
            f.Position=311;
            f.FailRead=true;
            Reject<IOException>(()=>log.StartFingerprint(),"initial scan I/O failure");
            Require(f.Position==311 && log.Fingerprint==null && !log.Faulted,"failed optional scan not installed");
            f.FailRead=false;
            log.StartFingerprint();
            f.FailRead=true;
            Require(log.Fingerprint!=null,"query reads no payload");
            Reject<IOException>(()=>log.Read(live,new byte[live.Length]),"read fails after activation");
            Require(log.Faulted && log.Fingerprint==null,"no receipt on faulted source");
        }
        using(var f=new WorkspaceFile(Sample("unexpected",two)))
        using(var log=new WorkspaceLog(f,id,false))
        {
            log.StartFingerprint();
            f.Position=f.Length;
            f.Write([1]);
            Require(log.Fingerprint==null,"unexpected physical growth invalidates digest");
        }
        Console.WriteLine("PASS workspace fingerprint: stream once, incremental appends, gaps, barriers, cancellation and faults");
    }
}

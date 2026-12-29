using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Managed callbacks and anonymous APFS page views only. No drive letter,
    // mount operation, device handle or writable disk image is involved.
    public static void NativeStreamEdits()
    {
        int before=count;
        string project=Environment.CurrentDirectory;
        Require(DriverLabLocation.Allowed(project) && typeof(Suite).Assembly.Location.StartsWith(
            Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "local stream tests only");
        using var art=new InputPath(Path.Combine(project,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(project,"artifacts","scratch")).FullName);
        using var pin=new InputPath(CycleCases.CreateWorkspaceDirectory());
        MountRuntime.Prepare();
        RunStreamEdits(pin);
        Console.WriteLine($"PASS  {count-before} large native stream checks");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void RunStreamEdits(InputPath pin)
    {
        const int mib=65536;
        const long length=11318484975,first=(1L<<32)-7,second=(1L<<33)-13;
        const string name="recording.bin";
        var layout=ChunkLayout.For(mib);
        Require(length==layout.MaxFileBytes-17,"independent file bound");
        using var blank=Fresh(mib,[],(_,_,_)=>throw new IOException("unexpected original data"));
        layout.ValidateBlank(blank);
        var catalog=InspectFresh(blank);
        byte[] header=new byte[4096];
        blank.Read(0,header);
        string id=Convert.ToHexString(SHA256.HashData(header));
        using var guard=WorkspaceFileGuard.Open(Path.Combine(pin.Folder,"changes.apfswork"),true);
        using var log=new WorkspaceLog(guard.Stream,id,true);
        log.StartFingerprint();
        var tree=new WorkspaceTree(catalog,log,static ()=>128L<<30);
        var quota=ChunkAdmission.Bind(layout,tree);
        using var seed=ChunkVolume.Create(mib,new Container(blank).Uuid,catalog.Volume.Uuid,
            catalog.Volume.Name,FreshTime+1000);
        ChunkWorkspace? prior=null;
        var versions=new List<ChunkVolume>();
        string? stopped=null;
        void Publish(bool final)
        {
            if(final || versions.Count>=2)throw new InvalidOperationException("Unexpected publication.");
            var captured=ChunkWorkspace.CaptureVerified(layout,catalog,id,tree,guard,prior,fileFlush:true);
            var parent=versions.LastOrDefault()??seed;
            versions.Add(parent.Next(FreshTime+2000+(ulong)versions.Count*100,captured.Items));
            prior=captured;
        }
        var fs=new WorkspaceFileSystem(tree,123,new MountCounters(),reason=>stopped=reason,publish:Publish);
        Require(fs.GetVolumeInfo(out var initial)==0 && initial.FreeSize==initial.TotalSize &&
            initial.TotalSize==(ulong)quota.CapacityBytes,"Windows sees the empty slot");
        Require(fs.Create("\\"+name,0,3,0,[],0,out var node,out var desc,out _,out _)==0,"open writable stream");
        void Resize(long value)
        {
            int status=fs.SetFileSize(node,desc,(ulong)value,false,out var info);
            Require(status==0 && info.FileSize==(ulong)value,$"resize {value} status {status:X8}");
        }
        void Write(long at,byte[] data,int expected=0)
        {
            var buffer=GCHandle.Alloc(data,GCHandleType.Pinned);
            try
            {
                int rc=fs.Write(node,desc,buffer.AddrOfPinnedObject(),(ulong)at,(uint)data.Length,false,false,
                    out uint written,out var info);
                Require(rc==expected && (rc==0?written==data.Length && info.FileSize==length:written==0),
                    $"write at {at} status {rc:X8}");
            }
            finally{buffer.Free();}
        }
        void Flush(int n)
        {
            int status=fs.Flush(node,desc,out var info);
            Require(status==0 && info.FileSize==length && versions.Count==n && stopped==null &&
                versions[^1].Verification is {Mode:ChunkReadMode.Full} v && v.LatestXid==n+1 &&
                v.Checkpoints==n+1 && v.Files==n && v.ComparedBytes==n*length &&
                prior!.Generation==tree.Generation,$"flush {n} status {status:X8} {stopped}");
            Console.WriteLine($"FLUSH  xid={n+1} compared={n*length} log={log.FileBytes}");
        }
        try
        {
            Resize(length);
            Write(0,"first bytes"u8.ToArray());
            Write(first,"cross the first boundary"u8.ToArray());
            Write(second,"cross the second boundary"u8.ToArray());
            Write(length-12,"original end"u8.ToArray());
            var old=(tree.Generation,tree.StoredBytes,tree.AdmissionSpace,log.Fingerprint);
            Require(fs.GetVolumeInfo(out var full)==0 && full.FreeSize==0 &&
                fs.SetFileSize(node,desc,(ulong)layout.MaxFileBytes+1,false,out _)==STATUS_DISK_FULL,
                "rounded stream fills quota");
            Write(layout.MaxFileBytes,[1],STATUS_DISK_FULL);
            Require(old==(tree.Generation,tree.StoredBytes,tree.AdmissionSpace,log.Fingerprint) &&
                stopped==null && versions.Count==0,"no side effects from refused growth");
            Flush(1);
            Resize(first+9);
            Require(fs.GetVolumeInfo(out var partial)==0 &&
                partial.FreeSize==(ulong)(layout.MaxFileBytes-(1L<<32)-4096),"truncation releases pages");
            Resize(length);
            Write(second+3,"rewritten across eight GiB"u8.ToArray());
            Write(length-10,"second end"u8.ToArray());
            Flush(2);
            fs.Cleanup(node,desc,"\\"+name,0);
            fs.Close(node,desc);
            Require(stopped==null && log.FileBytes<2L<<20,"bounded journal and clean handle close");

            // Pins computed from the byte ranges above and intervening zeroes,
            // independently of the journal, APFS writer and reader.
            var box=new Container(versions[1].View);
            Require(box.Latest.Xid==3 && box.Checkpoints.Count==3,"both versions selectable");
            var buffer=new byte[1048576-17];
            void Verify(int age,string expected)
            {
                var view=box.Inspect(box.Checkpoints[age]);
                var content=view.Read(view.Volumes.Single());
                var space=view.CheckSpace(content);
                var file=content.Root.Children.Single();
                Require(view.Checkpoint.Xid==(ulong)(3-age) && view.Historical==(age==1) &&
                    !content.Partial && !content.Faulted && content.Log.IsEmpty &&
                    content.Historical==(age==1) && content.NeedsAttention==(age==1) &&
                    content.VolumeSpace.Consistent &&
                    content.Allocations is {Complete:true,Conflicts:0,Unchecked:0} &&
                    space is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} &&
                    file.OriginalName==name && file.Length==length && file.Readable,"independent APFS view");
                if(age==1)
                {
                    Reject<InvalidDataException>(()=>ReopenEntries.ExtractHistory(view,content,default),
                        "a historical selection cannot seed a new publication");
                }
                else
                {
                    var row=ReopenEntries.ExtractHistory(view,content,default).Single();
                    Span<byte> tail=stackalloc byte[10];
                    Require(row.Length==length && row.Read!(length-10,tail)==10 &&
                        tail.SequenceEqual("second end"u8),"history provider reads above 8 GiB");
                }
                using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                for(long at=0;at<length;)
                {
                    int n=(int)Math.Min(length-at,buffer.Length);
                    content.Read(file,at,buffer.AsSpan(0,n));
                    digest.AppendData(buffer,0,n);
                    at+=n;
                }
                string actual=Convert.ToHexString(digest.GetHashAndReset());
                Require(actual==expected,$"xid {3-age} bytes {length} SHA-256 {actual}");
                Console.WriteLine($"READ  xid={3-age} bytes={length} sha256={actual}");
            }
            Verify(1,"6F075DCCCA52E5EFBE852147251066E93E4A6793E5B06FD8FE8D460AE860103D");
            Verify(0,"03BC3FFB88DC026514516A1FDB4A66CB5BE90E58373230CEABC2855CC32665A3");
        }
        finally{foreach(var item in versions.AsEnumerable().Reverse())item.Dispose();}
    }
}

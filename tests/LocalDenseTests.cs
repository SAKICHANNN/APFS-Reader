using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Images;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LocalDense(string root,Action<FreshImage>? inspect=null)
    {
        MountRuntime.Prepare();
        LimitCases.LocalDenseTransfer(root,inspect);
    }

    static partial class LimitCases
    {
        // A page's absolute file offset detects 32-bit wrap and aliasing.
        // Remaining bytes repeat, allowing the in-memory journal to share
        // only the parts it has actually compared byte for byte.
        const long DenseLength=WideSize-4096;
        const int DenseWindow=64<<20;
        const string DenseName=@"\video.bin";
        static void Stamp(byte[] data,long offset,int count)
        {
            for(int i=0;i<count;i+=Page)
                BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(i),offset+i);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void LocalDenseTransfer(string root,Action<FreshImage>? inspect)
        {
            string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","local-dense-"+Guid.NewGuid().ToString("N"))).FullName;
            var pair=LocalDrives.Create(Path.Combine(dir,"Dense.apfswork"),"Dense");
            using var session=Session.Image(pair.Starter.Path);
            var view=session.Inspect(session.Layout.Single());
            var catalog=session.Read(view.Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"dense local blank source");
            string identity=session.WorkspaceIdentity();
            byte[] data=new byte[DenseWindow];
            new Random(7194).NextBytes(data.AsSpan(0,Page));
            for(int i=Page;i<data.Length;i+=Page)data.AsSpan(0,Page).CopyTo(data.AsSpan(i));

            string path=Path.Combine(dir,"memory"),copy=Path.Combine(dir,"frozen");
            var clock=Stopwatch.StartNew();
            byte[] expected;
            string fingerprint;
            MemoryLog frozen;
            using(var file=new MemoryLog(path))
            using(var log=new WorkspaceLog(file,identity,true))
            {
                log.StartFingerprint();
                Require(log.Fingerprint==pair.InitialWorkspaceSha256,"fresh pair identity");
                var tree=new WorkspaceTree(catalog,log,()=>64L<<30);
                LocalDrives.Bind(LocalDrives.Connection(pair.Workspace),session,tree,pair.InitialWorkspaceSha256,default);
                expected=FillDense(tree,data,clock);
                fingerprint=log.Fingerprint??throw new InvalidDataException("Missing final journal check.");
                Require(log.FileBytes>WideSize && WorkspaceManifest.IsWide(log.Metadata!),"dense wide snapshot");
                Console.WriteLine($"WRITTEN {DenseLength} bytes, {log.Generation} commits, journal {log.FileBytes} bytes");
                frozen=file.FreezeTo(copy);
            }
            using(frozen)
            using(var cold=new WorkspaceLog(frozen,identity,false))
            {
                // Both the original stream and its log are closed. Verify
                // the complete journal again through a fresh read-only view.
                cold.StartFingerprint();
                Require(!frozen.CanWrite && cold.Fingerprint==fingerprint && cold.RecoveredTailBytes==0,
                    "cold storage fingerprint");
                var reopened=new WorkspaceTree(catalog,cold,()=>64L<<30);
                LocalDrives.Bind(LocalDrives.Connection(pair.Workspace),session,reopened,fingerprint,default);
                ReadDense(reopened,data,clock,expected);
                var size=FreshWorkspace.MeasureLocal(reopened,reopened.Generation,reopened.StoredBytes,default);
                Require(size.Length==64L<<30 && size.Prefix>DenseLength && size.Prefix<DenseLength+(256L<<20),
                    "standalone size includes every data page");
                Console.WriteLine($"EXPORT planning {size.Length} bytes, prefix {size.Prefix}. Checking the APFS view.");
                using var output=FreshWorkspace.Export(session,reopened,fit:true);
                Require(output.Length==size.Length && output.UsedBytes<=size.Prefix &&
                    InspectFresh(output).Find("video.bin")?.Length==DenseLength,"verified fitted image");
                inspect?.Invoke(output);
            }
            Require(new FileInfo(path).Length==0 && new FileInfo(copy).Length==0 &&
                new FileInfo(pair.Workspace).Length==4096,"no physical file used for the large payload");
            Console.WriteLine($"PASS  dense local replay and verified 64 GiB APFS projection in {clock.Elapsed.TotalSeconds:F1} s");
        }

        static byte[] FillDense(WorkspaceTree tree,byte[] data,Stopwatch clock)
        {
            var fs=new WorkspaceFileSystem(tree,78,new MountCounters(),m=>throw new Exception(m));
            Require(fs.Create(DenseName,0,3,0,[],DenseLength,out var node,out var handle,out var created,out _)==0 &&
                created.AllocationSize==DenseLength && created.FileSize==0,"largest dense allocation");
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var pin=GCHandle.Alloc(data,GCHandleType.Pinned);
            try
            {
                for(long at=0;at<DenseLength;at+=DenseWindow)
                {
                    int n=(int)Math.Min(DenseWindow,DenseLength-at);
                    Stamp(data,at,n);
                    digest.AppendData(data,0,n);
                    Require(fs.Write(node,handle,pin.AddrOfPinnedObject(),(ulong)at,(uint)n,false,false,
                        out uint written,out var info)==0 && written==n && info.FileSize==(ulong)(at+n),
                        "complete dense write at "+at);
                    if((at+DenseWindow)%(4L<<30)==0)
                        Console.WriteLine($"WRITE {at+n} bytes at {clock.Elapsed.TotalSeconds:F1} s");
                }
                long before=tree.Generation,end=tree.StoredBytes;
                Require(fs.GetVolumeInfo(out var quota)==0 && quota.FreeSize==0 &&
                    fs.Write(node,handle,pin.AddrOfPinnedObject(),DenseLength,1,false,false,out uint extra,out _)==
                        STATUS_DISK_FULL && extra==0 && !tree.Failed && before==tree.Generation && end==tree.StoredBytes,
                    "refuse an extra byte without append");
                Require(fs.Flush(node,handle,out _)==0,"dense flush");
            }
            finally
            {
                pin.Free();
                fs.Cleanup(node,handle,DenseName,0);
                fs.Close(node,handle);
            }
            return digest.GetHashAndReset();
        }

        static void ReadDense(WorkspaceTree tree,byte[] data,Stopwatch clock,byte[] expected)
        {
            var fs=new WorkspaceFileSystem(tree,79,new MountCounters(),m=>throw new Exception(m));
            Require(fs.Open(DenseName,0,1,out var node,out var handle,out var info,out _)==0 &&
                info.FileSize==DenseLength,"cold dense size");
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] read=new byte[DenseWindow];
            var pin=GCHandle.Alloc(read,GCHandleType.Pinned);
            try
            {
                for(long at=0;at<DenseLength;at+=DenseWindow)
                {
                    int n=(int)Math.Min(DenseWindow,DenseLength-at);
                    Stamp(data,at,n);
                    Require(fs.Read(node,handle,pin.AddrOfPinnedObject(),(ulong)at,DenseWindow,out uint got)==0 &&
                        got==n && read.AsSpan(0,n).SequenceEqual(data.AsSpan(0,n)),"dense read at "+at);
                    digest.AppendData(read,0,n);
                    if((at+DenseWindow)%(4L<<30)==0)
                        Console.WriteLine($"READ {at+n} bytes at {clock.Elapsed.TotalSeconds:F1} s");
                }
                Require(fs.Read(node,handle,pin.AddrOfPinnedObject(),DenseLength,1,out uint eof)==STATUS_END_OF_FILE &&
                    eof==0 && !tree.Failed,"end of high tail");
            }
            finally
            {
                pin.Free();
                fs.Cleanup(node,handle,DenseName,0);
                fs.Close(node,handle);
            }
            Require(digest.GetHashAndReset().AsSpan().SequenceEqual(expected),"complete dense read digest");
            Console.WriteLine($"SHA-256 {Convert.ToHexString(expected)}");
        }
    }
}

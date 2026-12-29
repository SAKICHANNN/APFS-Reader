using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Apfs.Mount;
using Apfs.Reader;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void DenseWorkspace(string root)
    {
        MountRuntime.Prepare();
        LimitCases.Dense(root);
    }

    static partial class LimitCases
    {
        // A distinct header in each page catches aliasing and offset wrap.
        // The remaining nonzero pattern repeats so the memory-backed stream
        // can store it once. All bytes cross the normal driver callbacks.
        internal static void Dense(string root)
        {
            string path=Path.GetFullPath(Path.Combine(root,"fixtures","case_sensitive.img"));
            Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))==Pin,"fixed dense fixture");
            using var session=Session.Image(path);
            var source=session.Read(session.Inspect(session.Layout.Single()).Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"dense source allocation");
            string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","dense-"+Guid.NewGuid().ToString("N"))).FullName;
            string target=Path.Combine(dir,"memory");
            const int window=16<<20;
            const long length=(4L<<30)+window+8195;
            byte[] pattern=new byte[Page],data=new byte[window],read=new byte[window];
            new Random(38041).NextBytes(pattern);
            for(int i=0;i<data.Length;i+=Page)pattern.CopyTo(data,i);
            void Fill(long offset,int count)
            {
                for(int i=0;i<count;i+=Page)
                    BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(i),offset+i);
            }
            var watch=Stopwatch.StartNew();
            using(var file=new MemoryLog(target))
            using(var log=new WorkspaceLog(file,Pin,true))
            {
                var tree=new WorkspaceTree(source,log,()=>32L<<30);
                var fs=new WorkspaceFileSystem(tree,47,new MountCounters(),m=>throw new Exception(m));
                const string name=@"\empty";
                Require(fs.Open(name,0,3,out var node,out var handle,out _,out _)==STATUS_SUCCESS,"open empty file");
                using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var pin=GCHandle.Alloc(data,GCHandleType.Pinned);
                try
                {
                    for(long pos=0;pos<length;pos+=window)
                    {
                        int count=(int)Math.Min(window,length-pos);
                        Fill(pos,count);
                        digest.AppendData(data,0,count);
                        Require(fs.Write(node,handle,pin.AddrOfPinnedObject(),(ulong)pos,(uint)count,false,false,
                            out uint n,out var info)==0 && n==count && info.FileSize==(ulong)(pos+count),"write complete range");
                    }
                    Require(fs.Flush(node,handle,out _)==0,"flush after final partial page");
                }
                finally
                {
                    pin.Free();
                    fs.Cleanup(node,handle,name,0);
                    fs.Close(node,handle);
                }
                var hash=digest.GetHashAndReset();
                Console.WriteLine($"Dense write {length} bytes in {watch.Elapsed.TotalSeconds:F2} s. Journal {log.FileBytes} bytes.");
                Require(log.FileBytes>length && log.Metadata!.AsSpan().StartsWith("APFSMAN2"u8),
                    "physical journal also crosses 4 GiB");
                log.VerifyCommitted();
                tree=new WorkspaceTree(source,log,()=>32L<<30);
                fs=new WorkspaceFileSystem(tree,48,new MountCounters(),m=>throw new Exception(m));
                Require(fs.Open(name,0,1,out node,out handle,out var after,out _)==0 &&
                    after.FileSize==length,"reopen file with exact size");
                pin=GCHandle.Alloc(read,GCHandleType.Pinned);
                try
                {
                    for(long pos=0;pos<length;pos+=window)
                    {
                        int count=(int)Math.Min(window,length-pos);
                        Fill(pos,count);
                        Require(fs.Read(node,handle,pin.AddrOfPinnedObject(),(ulong)pos,window,out uint n)==0 &&
                            n==count && data.AsSpan(0,count).SequenceEqual(read.AsSpan(0,count)),
                            "verify every byte of the reopened file");
                        digest.AppendData(read,0,count);
                    }
                    Require(fs.Read(node,handle,pin.AddrOfPinnedObject(),length,1,out var got)==STATUS_END_OF_FILE && got==0,
                        "EOF after the high tail");
                }
                finally
                {
                    pin.Free();
                    fs.Cleanup(node,handle,name,0);
                    fs.Close(node,handle);
                }
                Require(digest.GetHashAndReset().AsSpan().SequenceEqual(hash) && !tree.Failed,"independent read digest");
                Console.WriteLine($"Dense read {length} bytes. SHA-256 {Convert.ToHexString(hash)}.");
            }
            Require(new FileInfo(target).Length==0,"all journal records stayed in memory");
            Console.WriteLine($"PASS  dense callback write, flush and byte comparison in {watch.Elapsed.TotalSeconds:F2} s, no drive letter");
        }
    }
}

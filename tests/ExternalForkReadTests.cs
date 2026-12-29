using Apfs.Core;
using Apfs.Mount;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    static (byte[] Image,byte[] Plain) ExternalReadImage(string root)
    {
        var demo=File.ReadAllBytes(Path.Combine(root,"sample","DemoReader.apfs"));
        Require(demo.Length==4*MiB && Convert.ToHexString(SHA256.HashData(demo))==
            "2ECF87DFDF57ABF94BEB662F9E54ACFF5985B09744AA5594382FCFBC3E5B81FA","pinned external read fixture");
        byte[] plain=new byte[8192];
        for(int i=0;i<plain.Length;i++)plain[i]=(byte)(i%251);
        var header=ForkFixture.Header(4,plain.Length);
        var fork=ForkFixture.Legacy(ForkFixture.Zlib(plain));
        return (ForkFixture.Image(demo,plain.Length,header,fork),plain);
    }

    public static void ExternalForkReadTests(string root)
    {
        var (image,plain)=ExternalReadImage(root);
        const int header=ForkFixture.HeaderBlock*Bs;
        foreach(int field in new[]{0,15})
        {
            using var src=new BufferSource(image.ToArray());
            src.ChangeByteForTest(header+field);
            var tree=Open(src);
            var file=tree.Find("sample")!;
            Require(src.DataReads==0 && file.Readable && file.Resource==null,"defer first external header check");
            byte[] destination=[0xa5,0x5a];
            Reject<InvalidDataException>(()=>tree.Read(file,13,destination),"bad initial external header");
            Require(destination is [0xa5,0x5a] && src.DataReads>0 && !tree.Faulted,
                "initial bad header delivers nothing and is a file error");
        }

        foreach(int field in new[]{0,4,15})
        {
            var bytes=image.ToArray();
            using var src=new BufferSource(bytes);
            var tree=Open(src);
            var file=tree.Find("sample")!;
            byte[] data=new byte[37];
            tree.Read(file,19,data);
            Require(data.AsSpan().SequenceEqual(plain.AsSpan(19,data.Length)),"initial external plaintext");
            // 4 -> 10 is another valid fork codec. Never switch decoders after a successful read.
            bytes[header+field]^=field==4?(byte)14:(byte)1;
            byte[] destination=[0xa5,0x5a];
            long prior=src.DataReads;
            Reject<IOException>(()=>tree.Read(file,56,destination),"changed accepted external header");
            Require(tree.Faulted && src.DataReads>prior && destination is [0xa5,0x5a],
                "header change invalidates the catalog before returning bytes");
            prior=src.DataReads;
            Reject<IOException>(()=>tree.Read(file,0,destination),"faulted catalog stays closed");
            Require(src.DataReads==prior,"no source retry after invalidation");
        }

        using var shared=new BufferSource(image);
        var catalog=Open(shared);
        var item=catalog.Find("sample")!;
        Require(item.Readable && item.UsesCompression && shared.DataReads==0,"concurrent first read fixture");
        ConcurrentFirstReads().GetAwaiter().GetResult();
        async Task ConcurrentFirstReads()
        {
            // Hold the first header request until the peer is ready to enter Read.
            // Do not require both to reach the source together: a serialized first check is valid.
            using var peerReady=new ManualResetEventSlim();
            var firstHeader=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int headers=0;
            shared.ReadTrace=(offset,_)=>
            {
                if(offset!=header || Interlocked.Increment(ref headers)!=1)return;
                firstHeader.TrySetResult();
                if(!peerReady.Wait(TimeSpan.FromSeconds(10)))throw new TimeoutException("peer read did not start");
            };
            void Read(int pos)
            {
                byte[] data=new byte[511];
                catalog.Read(item,pos,data);
                Require(data.AsSpan().SequenceEqual(plain.AsSpan(pos,data.Length)),"concurrent external plaintext");
            }
            var first=Task.Run(()=>Read(119));
            try
            {
                await Task.WhenAny(firstHeader.Task,first).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                if(first.IsCompleted)await first.ConfigureAwait(false);
                Require(firstHeader.Task.IsCompleted,"first read fetched the external header");
                var second=Task.Run(()=>{peerReady.Set();Read(7631);});
                await Task.WhenAll(first,second).ConfigureAwait(false);
                Require(headers>=2 && !catalog.Faulted,"both reads validated the same header");
            }
            finally
            {
                peerReady.Set();
                shared.ReadTrace=null;
                await first.ConfigureAwait(false);
            }
        }
        Console.WriteLine("PASS  first bad external header, changed accepted header, concurrent first plaintext reads");
    }

    // Separate from the Core-only tests. Requires the installed WinFsp runtime but never a drive.
    public static void ExternalForkCallbackTests(string root)
    {
        MountRuntime.Prepare();
        ExternalForkReadCallback(root);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ExternalForkReadCallback(string root)
    {
        var (image,plain)=ExternalReadImage(root);
        using var src=new BufferSource(image);
        var tree=Open(src);
        var file=tree.Find("sample")!;
        var stats=new MountCounters();
        var fs=new ReadOnlyFileSystem(tree,1,stats,MountRole.Single);
        Require(fs.Open(file.Path,0,1,out var node,out var desc,out _,out _)==0,"open external fork body");
        try
        {
            IntPtr output=Marshal.AllocHGlobal(1);
            try
            {
                Require(fs.Read(node,desc,output,0,1,out var count)==0 && count==1 &&
                    Marshal.ReadByte(output)==plain[0],"first partial callback read");
                src.ChangeByteForTest(ForkFixture.HeaderBlock*Bs);
                Marshal.WriteByte(output,0x5a);
                long prior=src.DataReads;
                Require(fs.Read(node,desc,output,1,1,out count)<0 && count==0 && tree.Faulted &&
                    Marshal.ReadByte(output)==0x5a && src.DataReads>prior && stats.DecodedTailBytes==0,
                    "consecutive callback cannot return a saved tail after the header changes");
            }
            finally{Marshal.FreeHGlobal(output);}
        }
        finally{fs.Close(node,desc);}
    }
}

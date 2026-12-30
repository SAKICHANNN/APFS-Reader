using Apfs.Core;
using Apfs.Mount;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Both modes parse an entirely synthetic in-memory disk and exercise the
    // real managed read callback. Only the explicit mount mode takes a letter.
    public static void LargeFileChecks(string root,bool mount)
    {
        using var disk=new LargeFile.Disk(root);
        var catalog=Open(disk);
        var file=catalog.Find(LargeFile.Name)!;
        Require(!catalog.NeedsAttention && file is {Readable:true,ObjectId:47,Length:LargeFile.Size},
            "large fixture catalog and 64-bit dstream");
        LargeFile.Core(catalog,file);
        MountRuntime.Prepare();
        LargeFile.Callbacks(catalog);
        if(mount)LargeFile.Windows(catalog);
        else LargeFile.FailedReads(root);
    }

    static class LargeFile
    {
        internal const string Name=@"\读取测试\分段数据.bin";
        const int Block=4096;
        const long GiB=1L<<30,Two=2*GiB,Four=4*GiB;
        internal const long Size=Four+4*1024*1024+12345;
        const long Allocated=(Size+Block-1)/Block*Block;
        const ulong Salt=0xB2C8D47A91E53F6D;
        // Discontiguous: high physical offset, backwards jump, then a jump
        // past 4 GiB. Never allocate a buffer, stream or mapping of disk size.
        static readonly long[] Start=[3*GiB,16L<<20,6*GiB];

        internal sealed class Disk:ISource
        {
            readonly byte[] prefix=new byte[4<<20];
            public long Length=>7*GiB;
            internal long? FailAt;
            internal bool Interrupted;
            public Disk(string root)
            {
                using var input=File.OpenRead(Path.Combine(root,"sample","Demo.apfs"));
                Require(input.Length==prefix.Length,"only the small synthetic demo may be used");
                input.ReadExactly(prefix);
                Require(Convert.ToHexString(SHA256.HashData(prefix))==
                    "38CC626F9BA930C3F5609B228AE6DCCD7EDBF317608B65C00AA0D863CE8AA679","pinned demo bytes");
                foreach(int block in new[]{0,2})
                {
                    var nx=prefix.AsSpan(block*Block,Block);
                    WriteInt64LittleEndian(nx[40..],Length/Block);
                    FixtureChecksum(nx);
                }
                // Patch only inode 47 and its three existing extents in the
                // copy of the known leaf. No payload comes from the demo.
                var leaf=prefix.AsSpan(29*Block,Block);
                int mask=0;
                for(int i=0;i<ReadInt32LittleEndian(leaf[36..]);i++)
                {
                    int slot=56+i*8;
                    int key=56+ReadUInt16LittleEndian(leaf[42..])+ReadUInt16LittleEndian(leaf[slot..]);
                    ulong tag=ReadUInt64LittleEndian(leaf[key..]);
                    if((tag&((1UL<<60)-1))!=47)continue;
                    var value=leaf.Slice(Block-ReadUInt16LittleEndian(leaf[(slot+4)..]),ReadUInt16LittleEndian(leaf[(slot+6)..]));
                    if(tag>>60==3)
                    {
                        Require(ReadInt64LittleEndian(value[100..])==3*Block-37,"original segmented size");
                        WriteInt64LittleEndian(value[100..],Size);
                        WriteInt64LittleEndian(value[108..],Allocated);
                        WriteInt64LittleEndian(value[124..],Size);
                        mask|=8;
                    }
                    else
                    {
                        long offset=ReadInt64LittleEndian(leaf[(key+8)..]);
                        Require(tag>>60==8 && offset is 0 or Block or 2*Block && value.Length==24,"three demo runs");
                        int part=(int)(offset/Block);
                        WriteInt64LittleEndian(leaf[(key+8)..],part*Two);
                        WriteInt64LittleEndian(value,part==2?Allocated-Four:Two);
                        WriteInt64LittleEndian(value[8..],Start[part]/Block);
                        mask|=1<<part;
                    }
                }
                Require(mask==15,"patched exactly the intended layout");
                FixtureChecksum(leaf);
            }

            public void Read(long offset,Span<byte> target)
            {
                Bounds.Require(Length,offset,target.Length);
                if(FailAt is long at && offset<=at && at-offset<target.Length)
                {
                    Interrupted=true;
                    throw new IOException("Simulated disk read interruption.");
                }
                if(offset<prefix.Length)
                {
                    int take=(int)Math.Min(target.Length,prefix.Length-offset);
                    prefix.AsSpan((int)offset,take).CopyTo(target);
                    target=target[take..];offset+=take;
                }
                // Every aligned word encodes its physical address, independent
                // of the APFS extent map. Keep the final GPT probe area empty.
                int generated=(int)Math.Clamp(Length-65536-offset,0,target.Length);
                target[generated..].Clear();
                target=target[..generated];
                Span<byte> word=stackalloc byte[8];
                while(!target.IsEmpty)
                {
                    int skip=(int)(offset&7),take=Math.Min(8-skip,target.Length);
                    ulong stamp=unchecked((ulong)(offset/8+1)*Salt);
                    WriteUInt64LittleEndian(word,stamp^(stamp>>32));
                    word.Slice(skip,take).CopyTo(target);
                    target=target[take..];offset+=take;
                }
            }
            public void Dispose(){}
        }

        // Independent of APFS, the catalog reader, and the synthetic source's
        // byte-copy code. Detect a wrapped position even on a short tail read.
        static byte Expected(long logical)
        {
            long at=logical<Two?3*GiB+logical:logical<Four?(16L<<20)+logical-Two:6*GiB+logical-Four;
            ulong code=unchecked((ulong)((at>>3)+1)*Salt);
            return (byte)((code^(code>>32))>>(8*(int)(at&7)));
        }
        static void Check(string layer,long offset,ReadOnlySpan<byte> bytes,int requested)
        {
            int wanted=(int)Math.Max(0,Math.Min(Size-offset,requested));
            Require(bytes.Length==wanted,$"{layer} at {offset}: {bytes.Length} of {wanted}");
            for(int i=0;i<bytes.Length;i++)
                if(bytes[i]!=Expected(offset+i))
                    throw new IOException($"{layer} at {offset+i}: got {bytes[i]}, expected {Expected(offset+i)}");
        }
        delegate int Read(long offset,Span<byte> target);
        static void Cases(string layer,Read read)
        {
            void Probe(long offset,int size)
            {
                var bytes=new byte[size+2];
                bytes.AsSpan().Fill(0xCB);
                int n=read(offset,bytes.AsSpan(1,size));
                Check(layer,offset,bytes.AsSpan(1,n),size);
                Require(bytes[0]==0xCB && bytes[^1]==0xCB,"no write outside requested slice");
            }
            foreach(long boundary in new[]{Two,Four,Size})
            {
                Probe(boundary-1,2);Probe(boundary-17,129);
                Probe(boundary-65539,131085);Probe(boundary,4097);Probe(boundary+13,4097);
            }
            Probe(0,4097);Probe(Four,0);Probe(Size-1,1);
            Probe(0,1);Probe(Two,1);Probe(Four,1);
            Probe(Four-1048591,1048657); // also spans two callback scratch chunks
            var rng=new Random(58471);
            for(int i=0;i<64;i++)Probe(rng.NextInt64(Size),rng.Next(1,32769));
            Parallel.For(0,96,new ParallelOptions{MaxDegreeOfParallelism=4},i=>
            {
                long edge=(i%3) switch{0=>Two,1=>Four,_=>Size};
                Probe(edge-1-(i*769)%32768,32769);
            });
            Console.WriteLine($"PASS  {layer}  {Size} bytes, 182 ranges including 2/4 GiB and unaligned EOF");
        }

        internal static void Core(Catalog catalog,Entry file)
        {
            // Precomputed independently with integer arithmetic. In particular
            // even a one-byte read at 0 / 2 GiB / 4 GiB distinguishes all three.
            foreach(var (offset,expected) in new (long,string)[]{
                (0,"016D93F96C527630"),(Two-8,"E9D1CB2EE9D1CB26"),(Two,"4F2E9E3D22111B42"),
                (Four-8,"9E90D0859E907038"),(Four,"32EFC6AF5FD023AE"),(Size-8,"7081FFD339A83726")})
            {
                byte[] marker=new byte[8];
                catalog.Read(file,offset,marker);
                Check("marker",offset,marker,8);
                Require(Convert.ToHexString(marker)==expected,"fixed nonzero boundary marker at "+offset);
                Console.WriteLine($"  {offset,12}  {Convert.ToHexString(marker)}");
            }
            Cases("Catalog.Read",(offset,target)=>
            {
                int n=(int)Math.Max(0,Math.Min(Size-offset,target.Length));
                if(n>0)catalog.Read(file,offset,target[..n]);
                return n;
            });
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Callbacks(Catalog catalog)
        {
            var stats=new MountCounters();
            var fs=new ReadOnlyFileSystem(catalog,1,stats,MountRole.Single);
            Require(fs.Open(Name,0,1,out var node,out var desc,out var info,out var path)==0,"open segmented file");
            try
            {
                Require(info.FileSize==Size && info.AllocationSize==Allocated && path==Name,"64-bit open metadata");
                Require(fs.GetFileInfo(node,desc,out info)==0 && info.FileSize==Size,"64-bit callback file size");
                Cases("ReadOnlyFileSystem.Read",(offset,target)=>
                {
                    var buffer=Marshal.AllocHGlobal(target.Length+2);
                    try
                    {
                        byte[] staged=new byte[target.Length+2];
                        staged.AsSpan().Fill(0xAD);
                        Marshal.Copy(staged,0,buffer,staged.Length);
                        int status=fs.Read(node,desc,buffer+1,(ulong)offset,(uint)target.Length,out uint n);
                        int expected=offset>=Size && target.Length>0?unchecked((int)0xC0000011):0; // STATUS_END_OF_FILE
                        Require(status==expected && n<=target.Length,$"callback at {offset} status 0x{status:X8} count {n}");
                        Marshal.Copy(buffer,staged,0,staged.Length);
                        Require(staged[0]==0xAD && !staged.AsSpan(1+(int)n).ContainsAnyExcept((byte)0xAD),
                            "callback did not overwrite EOF or guards");
                        staged.AsSpan(1,(int)n).CopyTo(target);
                        return (int)n;
                    }
                    finally{Marshal.FreeHGlobal(buffer);}
                });
            }
            finally{fs.Cleanup(node,desc,null!,0);fs.Close(node,desc);}
            Require(stats.Errors==0 && stats.Activity is {ActiveReads:0,OpenReadHandles:0} && !catalog.Faulted,
                "large-file callback cleanup");
        }

        // A failed multi-window read must report zero bytes, clear completed
        // windows only and preserve bytes outside the transferred prefix.
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void FailedReads(string root)
        {
            const int window=1<<20,count=3*window+137;
            foreach(int complete in new[]{0,1,2,3})
            {
                using var disk=new Disk(root);
                var catalog=Open(disk);
                var stats=new MountCounters();
                var fs=new ReadOnlyFileSystem(catalog,1,stats,MountRole.Single);
                Require(fs.Open(Name,0,1,out var node,out var desc,out _,out _)==0,"open simulated disk");
                byte[] bytes=new byte[count+2];
                bytes.AsSpan().Fill(0xAD);
                IntPtr buffer=Marshal.AllocHGlobal(bytes.Length);
                try
                {
                    Marshal.Copy(bytes,0,buffer,bytes.Length);
                    int copied=complete*window;
                    disk.FailAt=Start[2]+copied+39;
                    int status=fs.Read(node,desc,buffer+1,Four,count,out uint seen);
                    Require(disk.Interrupted && status<0 && seen==0 && stats.Errors>0 && stats.Reads==0 &&
                        stats.BytesRead==0 && stats.Activity.ActiveReads==0,"discard interrupted read and report failure");
                    Marshal.Copy(buffer,bytes,0,bytes.Length);
                    Require(bytes[0]==0xAD && !bytes.AsSpan(1+copied).ContainsAnyExcept((byte)0xAD),
                        "untransferred part and guards left alone");
                    Require(!bytes.AsSpan(1,copied).ContainsAnyExcept((byte)0),
                        $"discard data from {complete} completed windows on error");
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                    fs.Cleanup(node,desc,null!,0);
                    fs.Close(node,desc);
                }
                Require(stats.Activity.OpenReadHandles==0,"close after failed read");
            }
            Console.WriteLine("PASS  interrupted read-only callbacks after 0, 1, 2 and 3 MiB at a 4 GiB offset");
        }

        internal static void Windows(Catalog catalog)
        {
            char letter=TemporaryLetter();
            using(var drive=DriveMount.Start(catalog,letter))
            {
                drive.Check();
                string path=letter+":"+Name;
                Require(new FileInfo(path).Length==Size,"Win32 file size");
                using(var handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.Read,FileOptions.Asynchronous|FileOptions.RandomAccess))
                {
                    Require(RandomAccess.GetLength(handle)==Size,"64-bit Windows handle");
                    Cases("Windows RandomAccess.Read",(offset,target)=>RandomAccess.Read(handle,target,offset));
                }
                using(var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1,FileOptions.RandomAccess))
                {
                    Require(stream.Length==Size,"64-bit stream length");
                    foreach(long edge in new[]{Two,Four,Size})
                    {
                        byte[] bytes=new byte[8192];
                        Require(stream.Seek(edge-37,SeekOrigin.Begin)==edge-37,"64-bit seek");
                        int n=stream.Read(bytes);
                        Check("FileStream",edge-37,bytes.AsSpan(0,n),bytes.Length);
                        Require(stream.Position==edge-37+n,"64-bit cursor");
                    }
                    Require(stream.ReadByte()==-1 && stream.Seek(-1,SeekOrigin.End)==Size-1 &&
                        stream.ReadByte()==Expected(Size-1) && stream.ReadByte()==-1,"tail and EOF seek");
                }
                using(var mapping=MemoryMappedFile.CreateFromFile(path,FileMode.Open,null,0,MemoryMappedFileAccess.Read))
                {
                    foreach(long offset in new[]{Two-13,Four-13,Four+65539,Size-8193})
                    {
                        byte[] bytes=new byte[8193];
                        using var view=mapping.CreateViewAccessor(offset,bytes.Length,MemoryMappedFileAccess.Read);
                        int n=view.ReadArray(0,bytes,0,bytes.Length);
                        Check("mapped view",offset,bytes.AsSpan(0,n),bytes.Length);
                    }
                }
                drive.Check();
                Require(drive.Counters.Errors==0 && drive.Counters.Reads>0 && !catalog.Faulted,"healthy WinFsp data path");
            }
            Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"release large-file test letter");
            Console.WriteLine("PASS  64-bit file size, seeks, four bounded read-only views and clean unmount");
        }
    }
}

using System.Diagnostics;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Export;
using Apfs.Mount;
using Apfs.Reader;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void BitmapStreams(string dir)
    {
        foreach(int id in Enumerable.Range(1,16).Append(19))
        {
            string path=Path.Combine(dir,id.ToString("000"));
            byte[] source=File.ReadAllBytes(path+"-compressed");
            byte[] plain=File.ReadAllBytes(path+"-original");
            byte[] output=new byte[plain.Length];
            BitmapCompression.Expand(source,output);
            Require(plain.AsSpan().SequenceEqual(output),"independent LZBITMAP pair "+id);
            if(plain.Length<=65536)
                Require(Compression.Decode(13,source,plain.Length).AsSpan().SequenceEqual(plain),"inline LZBITMAP pair "+id);
            else Reject<InvalidDataException>(()=>Compression.Decode(13,source,plain.Length),"APFS unit bound");
            void Bad(byte[] bytes)=>Reject<InvalidDataException>(()=>BitmapCompression.Expand(bytes,output),"malformed bitmap "+id);
            Bad([..source,1]);
            Bad([..source,..source]);
            Bad(source[..^1]);
            Bad(source[..^6]);
            Reject<InvalidDataException>(()=>BitmapCompression.Expand(source,output.AsSpan(1)),"LZBITMAP output too short");
            Reject<InvalidDataException>(()=>BitmapCompression.Expand(source,new byte[plain.Length+1]),"LZBITMAP output too long");
            for(int cut=0;cut<Math.Min(source.Length,40);cut++)Bad(source[..cut]);
            foreach(int pos in new[]{0,1,2,3,6,9})
            {
                var wrong=source.ToArray();
                wrong[pos]^=128;Bad(wrong);
            }
            if(id==6)
            {
                foreach(int field in new[]{10,13,16})
                {
                    var wrong=source.ToArray();
                    wrong.AsSpan(field,3).Clear();Bad(wrong);
                }
            }
        }
        Reject<InvalidDataException>(()=>Compression.Decode(10,[0,5,6],2),"unrecognized uncompressed chunk marker");
        Reject<InvalidDataException>(()=>Compression.Decode(9,[0xcc,1,2],3),"missing raw bytes");
        Reject<InvalidDataException>(()=>Compression.Decode(1,[0,5,6],2),"uncompressed xattr is exact-sized");
        Reject<InvalidDataException>(()=>Compression.Decode(14,[0xff,1],2),"bad stored bitmap length");
        Console.WriteLine("PASS  17 external LZBITMAP pairs including history across chunks, strict sizes and invalid records");
    }

    internal static void MacCompression(string root,bool mount)
    {
        string dir=Path.Combine(root,"bitmap-tests");
        BitmapStreams(dir);
        ResourceBlocks();
        string image=Path.Combine(root,"sample","MacCompression.apfs");
        using var session=Session.Image(image);
        var view=session.Inspect(session.Layout.Single());
        var catalog=session.Read(view,view.Selection.Volumes.Single());
        Require(!catalog.NeedsAttention && catalog.Stats.ReadableFiles==10,"modern fixture catalog");
        foreach(var file in catalog.Root.Children)
        {
            byte[] known=File.ReadAllBytes(Path.Combine(dir,"expect-"+file.Name));
            string digest=Convert.ToHexStringLower(SHA256.HashData(known));
            Require(catalog.ComputeHash(file)==digest && catalog.ComputeHash(file)==digest && file.Resource==null,
                "independent file "+file.Name);
            Ranges(catalog,file,known,100);
            for(int at=65536;at<known.Length;at+=65536)
            {
                Span<byte> across=new byte[113];
                catalog.Read(file,at-41,across);
                Require(across.SequenceEqual(known.AsSpan(at-41,113)),"cross compressed boundary");
            }
        }
        Console.WriteLine("PASS  10 APFS paths, known digests, fragmented resources, 1,000 concurrent random reads");
        var folder=Path.GetFullPath(Path.Combine(root,"copy-test",Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(folder);
        var result=VerifiedCopy.Run(session.Plan([catalog.Root],includeAttributes:true),folder);
        Require(result is {Complete:true,VerifiedFiles:10,VerifiedAttributes:0} &&
            ArchiveAudit.Run(result.Folder,result.ManifestSha256).Complete,"compressed extraction and pinned audit");
        if(mount)
        {
            char ch=TemporaryLetter();
            using(var drive=session.Attach(ch))
            {
                drive.Check();
                Parallel.ForEach(catalog.Root.Children,new ParallelOptions{MaxDegreeOfParallelism=3},file=>
                {
                    var expected=File.ReadAllBytes(Path.Combine(dir,"expect-"+file.Name));
                    string path=Path.Combine(drive.Root,file.Name);
                    Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(expected),"mounted content "+file.Name);
                    using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1,FileOptions.RandomAccess);
                    var rnd=new Random((int)file.ObjectId);
                    for(int i=0;i<32;i++)
                    {
                        int pos=rnd.Next(expected.Length);
                        input.Position=pos;
                        var range=new byte[Math.Min(4085,expected.Length-pos)];
                        input.ReadExactly(range);
                        Require(range.AsSpan().SequenceEqual(expected.AsSpan(pos,range.Length)),"mounted seek");
                    }
                });
                Require(drive.Counters.Errors==0,"no mounted compression errors");
                Console.WriteLine($"PASS  Windows compressed paths and 320 seeks, {drive.Counters.Reads} requests");
            }
            Require(SpinWait.SpinUntil(()=>DriveLetters.Free(ch),5000),"compression drive released");
            MountedTailCost(image,ch);
        }
        ForkReadCost(image);
        TailCases(image);
        Console.WriteLine($"PASS  {count:N0} transparent compression checks");
    }
    static void ForkReadCost(string image)
    {
        var raw=new BufferSource(File.ReadAllBytes(image));
        var c=Open(raw);
        foreach(string path in new[]{"fork-4.bin","fork-10.bin","fork-14.bin","stream-13.bin"})
        {
            var e=c.Find(path)!;
            foreach(int window in new[]{4096,1048576})
            {
                var b=new byte[e.Length];
                c.Verify();
                raw.DataReads=0;
                var sw=Stopwatch.StartNew();
                for(int at=0;at<e.Length;at+=window)c.Read(e,at,b.AsSpan(at,(int)Math.Min(window,e.Length-at)));
                sw.Stop();
                long calls=raw.DataReads;
                Require(Convert.ToHexStringLower(SHA256.HashData(b))==c.ComputeHash(e),"benchmark reads");
                Console.WriteLine($"READ  {path} at {window} B, {calls} source requests, {sw.Elapsed.TotalMilliseconds:F2} ms");
                if(window!=4096)continue;
                var slots=new TailBudget();
                var stats=new MountCounters();
                using var handle=new DecodedTail(c,e,slots,stats);
                var got=new byte[b.Length];
                raw.DataReads=0;
                for(int at=0;at<e.Length;at+=window)handle.Read(e,at,got.AsSpan(at,(int)Math.Min(window,e.Length-at)),0);
                Require(b.AsSpan().SequenceEqual(got) && slots.Active==0 && stats.DecodedTailBytes>0,"same content via sequential tail");
                Require(raw.DataReads<=calls/3,"repeated source requests avoided");
                Console.WriteLine($"WIN   {path} at {window} B, {raw.DataReads} source requests, {stats.DecodedTailBytes} decoded bytes reused once");
            }
        }
    }
}

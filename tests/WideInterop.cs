using System.Buffers.Binary;
using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    // A pipe carries reads of a single generated image. There is no file,
    // device or path parameter. Do not write text to standard output here.
    internal static void WideInteropStream(string mode)
    {
        if(!Console.IsInputRedirected || !Console.IsOutputRedirected)
            throw new InvalidOperationException("Use tools/check-wide-interop.py");
        if(mode=="interop-import-stream")
        {
            // Keep the applied sink alive through both independent readers.
            // The transaction object is already gone when the pipe opens.
            Console.SetOut(Console.Error);
            WideImportTests(true,image=>ServeImage(image,"APFSIM64"u8,13L<<30,262144));
            return;
        }
        if(mode=="interop-local-stream")
        {
            // The binary protocol owns stdout. Progress from the callback
            // tests goes to stderr, including failures before the handshake.
            Console.SetOut(Console.Error);
            LocalDense("artifacts",image=>ServeImage(image,"APFSLD32"u8,35L<<30,524288));
            return;
        }
        Require(mode is "interop-wide-stream" or "interop-patch-stream","unknown image fixture");
        const int page=4096;
        const long size=64L<<30;
        var layout=ChunkLayout.For(65536);
        long length=(layout.VolumeWidth-17)*4096L-17;
        Require(length==11_318_484_975L && ChunkActiveImage.Supports(size) &&
            NativeVolumes.MaxFileBytes(65536)==length+17 && NativeVolumes.DiskSizesMiB.Contains(65536),
            "offline readback uses the full flat-image geometry");
        byte[] pattern=new byte[page];
        for(int i=0;i<page;i++)pattern[i]=(byte)((i*37+17)^(i>>7));
        int Read(long offset,Span<byte> target)
        {
            int total=target.Length;
            Span<byte> header=stackalloc byte[8];
            while(!target.IsEmpty)
            {
                int start=(int)(offset%page);
                int part=Math.Min(target.Length,page-start);
                pattern.AsSpan(start,part).CopyTo(target);
                // The same relative position above 4 GiB must be distinguishable.
                if(start<header.Length)
                {
                    BinaryPrimitives.WriteInt64LittleEndian(header,offset-start);
                    header.Slice(start,Math.Min(part,header.Length-start)).CopyTo(target);
                }
                offset+=part;
                target=target[part..];
            }
            return total;
        }

        const ulong t=FreshTime+1000;
        using var seed=ChunkVolume.Create(layout.MiB,Guid.NewGuid(),Guid.NewGuid(),"APFS Video",FreshTime);
        var file=new ChunkItem(16,2,"Footage.bin",length,Read,t,t,t,t);
        using var latest=seed.Next(t,[file],ChunkReadMode.Full);
        var report=latest.Verification;
        Require(report.Checkpoints==2 && report.Files==1 && report.TotalBytes==length &&
            report.ComparedBytes==length && report.Mode==ChunkReadMode.Full &&
            latest.View.Length==size,"wide checkpoint readback");

        if(mode=="interop-patch-stream")
        {
            var current=ExistingVolume.InspectGenerated(latest.View);
            ExistingVolume.Revision.Publication Patch(long offset,int count,int key)
            {
                var edit=ExistingVolume.Revision.Patch(current,16,offset,ExistingBody(key,count),t+(ulong)key*1000);
                int pages=(int)((offset%page+count+page-1)/page);
                Require(edit.RetiredBlocks==pages && edit.PayloadPages.Length==pages,"edited page count");
                var change=new ExistingVolume.Revision.Publication(edit);
                current=change.Verified;
                Require(current.Checkpoint.Xid==(ulong)key-30 && current.DataPages==(length+page-1)/page,
                    "edited file geometry");
                return change;
            }
            Patch((4L<<30)-5,8198,33);
            Patch((8L<<30)-7,131087,34);
            var final=Patch(length-37,37,35);
            using var image=final.ViewAt(PublicationStage.Clean);
            ServeImage(image,"APFSPT64"u8,13L<<30,262144);
            return;
        }
        ServeImage(latest.View,"APFS64v1"u8,13L<<30,262144);
    }

    static void ServeImage(ISource image,ReadOnlySpan<byte> magic,long remaining,int limit)
    {
        long size=image.Length;
        Require(size==64L<<30 && magic.Length==8,"unexpected interop image");
        using var input=new BinaryReader(Console.OpenStandardInput());
        using var output=new BinaryWriter(Console.OpenStandardOutput());
        output.Write(magic);
        output.Write(size);
        output.Flush();
        var buffer=new byte[1<<20];
        for(int requests=0;requests<limit;requests++)
        {
            long offset=input.ReadInt64();
            int count=input.ReadInt32();
            if(offset==0 && count==0 && requests>0)return;
            if(count<1 || count>buffer.Length || count>remaining || offset<0 || offset>size-count)
                throw new InvalidDataException("Invalid test image read.");
            image.Read(offset,buffer.AsSpan(0,count));
            output.Write(buffer,0,count);
            output.Flush();
            remaining-=count;
        }
        throw new InvalidDataException("Too many test image reads.");
    }
}

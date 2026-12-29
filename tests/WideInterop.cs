using System.Buffers.Binary;
using Apfs.Reader;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    // A pipe carries reads of a single generated image. There is no file,
    // device or path parameter. Do not write text to standard output here.
    internal static void WideInteropStream()
    {
        if(!Console.IsInputRedirected || !Console.IsOutputRedirected)
            throw new InvalidOperationException("Use tools/check-wide-interop.py");
        const int page=4096;
        const long size=64L<<30;
        var layout=ChunkLayout.For(65536);
        long length=(layout.VolumeWidth-17)*4096L-17;
        Require(length==11_318_484_975L && !ChunkActiveImage.Supports(size) &&
            !NativeVolumes.SizesMiB.Contains(65536),"offline wide layout");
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

        using var input=new BinaryReader(Console.OpenStandardInput());
        using var output=new BinaryWriter(Console.OpenStandardOutput());
        output.Write("APFS64v1"u8);
        output.Write(latest.View.Length);
        output.Flush();
        var buffer=new byte[1<<20];
        long remaining=13L<<30;
        for(int requests=0;requests<262144;requests++)
        {
            long offset=input.ReadInt64();
            int count=input.ReadInt32();
            if(offset==0 && count==0 && requests>0)return;
            if(count<1 || count>buffer.Length || count>remaining || offset<0 || offset>size-count)
                throw new InvalidDataException("Invalid test image read.");
            latest.View.Read(offset,buffer.AsSpan(0,count));
            output.Write(buffer,0,count);
            output.Flush();
            remaining-=count;
        }
        throw new InvalidDataException("Too many test image reads.");
    }
}

using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.ComponentModel;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    // A small subset of APFSVEC1 for synthetic blank volumes. Only the
    // test process accepts a pipe. It cannot take a path or start a host.
    static (long Length,List<(long At,byte[] Data)> Runs,string Digest) ReadFormatterVector(Stream pipe)
    {
        Span<byte> header=stackalloc byte[16];
        pipe.ReadExactly(header);
        long length=ReadInt64LittleEndian(header[8..]);
        if(!header[..8].SequenceEqual("APFSVEC1"u8) || length>16L<<30 ||
            !ExistingVolume.RevisionSize(length))
            throw new InvalidDataException("Expected a supported formatter vector.");
        var runs=new List<(long,byte[])>();
        long end=0;
        int remaining=MiB;
        while(true)
        {
            pipe.ReadExactly(header[..12]);
            long at=ReadInt64LittleEndian(header);
            int size=ReadInt32LittleEndian(header[8..]);
            if(at==length && size==0 && end!=0)break;
            if(at<end || at%Bs!=0 || end==0 && at!=0 || size<=0 || size%Bs!=0 ||
                size>remaining || at>length-size)
                throw new InvalidDataException("Invalid synthetic page range.");
            var data=new byte[size];
            pipe.ReadExactly(data);
            runs.Add((at,data));
            end=at+size;
            remaining-=size;
        }
        Span<byte> digest=stackalloc byte[32];
        pipe.ReadExactly(digest);
        if(pipe.ReadByte()!=-1)throw new InvalidDataException("Extra vector data.");
        return (length,runs,Convert.ToHexString(digest));
    }

    static void CheckFormatterVector()
    {
        using var blank=GeneratedBase(ChunkLayout.For(192));
        using var exported=new MemoryStream();
        var receipt=LabChunkVector.Export(blank,exported);
        exported.Position=0;
        var parsed=ReadFormatterVector(exported);
        Require(parsed.Length==receipt.Length && parsed.Runs.Count==receipt.Runs &&
            parsed.Digest==receipt.ImageSha256,"binary control matches the sparse exporter");
        foreach(var (at,data) in parsed.Runs)
        {
            var expected=new byte[data.Length];
            blank.Read(at,expected);
            Require(data.SequenceEqual(expected),"exported control pages");
        }

        using var stream=new MemoryStream();
        using var writer=new BinaryWriter(stream);
        writer.Write("APFSVEC1"u8);
        writer.Write(4L*MiB);
        writer.Write(0L);writer.Write(Bs);writer.Write(new byte[Bs]);
        writer.Write(4L*MiB);writer.Write(0);writer.Write(new byte[32]);
        byte[] body=stream.ToArray();
        using var valid=new MemoryStream(body);
        var control=ReadFormatterVector(valid);
        Require(control.Length==4*MiB && control.Runs.Count==1 && control.Runs[0].Data.Length==Bs,
            "bounded synthetic page reader");
        foreach(var (offset,value) in new (int,long)[]{(0,0),(8,4L*MiB+1),(8,long.MaxValue),(16,Bs),
            (24,0),(24,MiB+Bs),(24,-1),(28+Bs,0),(28+Bs,long.MaxValue)})
        {
            var bad=body.ToArray();
            WriteInt64LittleEndian(bad.AsSpan(offset),value);
            if(offset==28+Bs)WriteInt32LittleEndian(bad.AsSpan(offset+8),Bs);
            using var test=new MemoryStream(bad);
            Reject<InvalidDataException>(()=>ReadFormatterVector(test),"invalid page vector");
        }
        // Move the terminator with the declared length so that only the
        // test pipe ceiling distinguishes the two otherwise valid inputs.
        foreach(long length in new[]{16L<<30,(16L<<30)+Bs})
        {
            var bounded=body.ToArray();
            WriteInt64LittleEndian(bounded.AsSpan(8),length);
            WriteInt64LittleEndian(bounded.AsSpan(28+Bs),length);
            using var sample=new MemoryStream(bounded);
            if(length==16L<<30)Require(ReadFormatterVector(sample).Length==length,"largest pipe input");
            else Reject<InvalidDataException>(()=>ReadFormatterVector(sample),"keep synthetic pipe bounded");
        }
        using var extra=new MemoryStream([..body,1]);
        Reject<InvalidDataException>(()=>ReadFormatterVector(extra),"trailing vector bytes");
        using var shortInput=new MemoryStream(body[..^1]);
        Reject<EndOfStreamException>(()=>ReadFormatterVector(shortInput),"truncated vector digest");
    }

    public static int ExistingVector(bool interrupt,int sector=0)
    {
        Require((sector==0 || !interrupt && sector is 512 or 4096) &&
            Console.IsInputRedirected && Console.IsOutputRedirected &&
            DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline formatter process");
        using var pipe=Console.OpenStandardInput();
        var vector=ReadFormatterVector(pipe);
        using var scratch=new InputPath(Path.GetFullPath(Path.Combine("artifacts","scratch")));
        Require(new DriveInfo(scratch.Folder[..3]).AvailableFreeSpace>2L<<30,"sparse test headroom");
        var disk=sector==0?null:new NativeDiskLayout(sector,vector.Length,Guid.NewGuid(),Guid.NewGuid());
        using var folder=new InputPath(ExistingScratch(disk==null?"formatter-":"disk-formatter-"));
        string suffix=disk==null?".apfs":".img";
        string root=folder.Folder,input=Path.Combine(root,"source"+suffix),output=Path.Combine(root,"saved"+suffix);
        long start=disk?.PartitionStart??0,stored=disk?.DiskBytes??vector.Length;
        Require(Path.GetDirectoryName(root)==scratch.Folder && !Directory.EnumerateFileSystemEntries(root).Any(),
            "empty formatter test folder");
        using(var handle=File.OpenHandle(input,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
        {
            const uint setSparse=0x900c4;
            if(!DeviceIoControl(handle,setSparse,IntPtr.Zero,0,IntPtr.Zero,0,out _,IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            Require(File.GetAttributes(handle).HasFlag(FileAttributes.SparseFile),"sparse generated input");
            RandomAccess.SetLength(handle,stored);
            if(disk!=null)
            {
                var frame=new GptEnvelope(disk);
                RandomAccess.Write(handle,frame.Leading,0);
                RandomAccess.Write(handle,frame.Trailing,start+vector.Length);
            }
            foreach(var run in vector.Runs)RandomAccess.Write(handle,run.Data,start+run.At);
            RandomAccess.FlushToDisk(handle);
        }
        string expected=disk==null?vector.Digest:CopyHash(input);
        var plan=NativeVolumes.PreviewCopy(input,output,expected);
        Require(plan.VolumeName=="Independent" && plan.Checkpoint==1 && plan.SourceSha256==expected &&
            plan.SourceDisk==disk && (plan.SourcePartitionSha256??plan.SourceSha256)==vector.Digest &&
            plan.PartitionBytes==vector.Length && plan.ImageBytes==stored &&
            !File.Exists(output) && !File.Exists(plan.Workspace),"clean control");
        MountRuntime.Prepare();
        int result=WorkspaceCalls.RunFormatter(plan,root,interrupt);
        if(disk!=null && result==0)Console.WriteLine("PASS  independent GPT formatter control");
        return result;
    }
}

using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.ComponentModel;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;
using Layout=Apfs.Reader.Transactions.ExistingVolume.CopyLayout;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Keep the original chunk and index counts, but shorten the last
    // empty chunk so that the last copy band contains one page.
    public static void ExistingTail(int sector=0)
    {
        Require(sector is 0 or 512 or 4096 && DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline tail tests");
        using var scratch=new InputPath(Path.GetFullPath(Path.Combine("artifacts","scratch")));
        Require(new DriveInfo(scratch.Folder[..3]).AvailableFreeSpace>2L<<30,"sparse test headroom");
        MountRuntime.Prepare();
        int start=count;
        var g=ChunkLayout.For(1024);
        const int drop=Layout.Unit/Bs-1;
        long length=g.Length-(long)drop*Bs;
        using var blank=GeneratedBase(g);
        var pages=new Dictionary<int,byte[]>();
        foreach(int block in new[]{0,g.Nx(1)})
        {
            var header=blank.Page(block);
            WriteUInt64LittleEndian(header.AsSpan(40),(ulong)(length/Bs));
            FixtureChecksum(header);
            pages.Add(block,header);
        }
        var sm=blank.Page(g.Data(1)+1);
        WriteUInt64LittleEndian(sm.AsSpan(48),(ulong)(length/Bs));
        WriteUInt64LittleEndian(sm.AsSpan(72),(ulong)(g.InitialFree-drop));
        // This test capacity falls below the 1 GiB queue boundary.
        // Use the independent formatter's value for exactly 261121 blocks.
        WriteUInt16LittleEndian(sm.AsSpan(264),58);
        FixtureChecksum(sm);
        pages.Add(g.Data(1)+1,sm);
        var index=blank.Page(g.Cib(1,0));
        var last=index.AsSpan(40+(g.Chunks-1)*32,32);
        Require(ReadUInt64LittleEndian(last[24..])==0 &&
            ReadUInt32LittleEndian(last[20..])==ChunkLayout.ChunkSize,"free last chunk");
        WriteUInt32LittleEndian(last[16..],ChunkLayout.ChunkSize-drop);
        WriteUInt32LittleEndian(last[20..],ChunkLayout.ChunkSize-drop);
        FixtureChecksum(index);
        pages.Add(g.Cib(1,0),index);
        using var shortened=blank.Overlay(pages);
        var prefix=new byte[g.First*Bs];
        shortened.Read(0,prefix);
        Require(prefix.Length is >Layout.Unit and <2*Layout.Unit,"two initial bands");

        foreach(byte marker in new byte[]{0,0xC7})
        {
            var disk=sector==0?null:new NativeDiskLayout(sector,length,Guid.NewGuid(),Guid.NewGuid());
            string suffix=disk==null?".apfs":".img";
            long startAt=disk?.PartitionStart??0,stored=disk?.DiskBytes??length;
            using var folder=new InputPath(ExistingScratch(disk==null?"tail-":"disk-tail-"));
            string root=folder.Folder,input=Path.Combine(root,"source"+suffix),output=Path.Combine(root,"saved"+suffix);
            Require(Path.GetDirectoryName(root)==scratch.Folder && !Directory.EnumerateFileSystemEntries(root).Any(),
                "private synthetic directory");
            using(var handle=File.OpenHandle(input,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                const uint setSparse=0x900c4;
                if(!DeviceIoControl(handle,setSparse,IntPtr.Zero,0,IntPtr.Zero,0,out _,IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                Require(File.GetAttributes(handle).HasFlag(FileAttributes.SparseFile),"sparse test input");
                RandomAccess.SetLength(handle,stored);
                if(disk!=null)
                {
                    var frame=new GptEnvelope(disk);
                    RandomAccess.Write(handle,frame.Leading,0);
                    RandomAccess.Write(handle,frame.Trailing,startAt+length);
                }
                RandomAccess.Write(handle,prefix,startAt);
                if(marker!=0)RandomAccess.Write(handle,[marker],startAt+length-1);
                RandomAccess.FlushToDisk(handle);
            }
            string digest=CopyHash(input);
            var plan=NativeVolumes.PreviewCopy(input,output,digest);
            long bands=marker==0 && disk==null?2:3;
            Require(plan.SourceDisk==disk && plan.ImageBytes==stored && plan.PartitionBytes==length &&
                plan.UsesSparseStorage && plan.EditBytes==128L<<20 &&
                plan.SeedBytes==bands*Layout.Unit+stored-length && plan.MinimumFreeBytes<length &&
                plan.Request('q').Validate(true).NativeExistingBytes==length,"one-page tail budget");
            Require(WorkspaceCalls.RunFormatter(plan,root,false)==0,"tail test publication");
            foreach(string path in new[]{input,output,Path.Combine(root,"replay"+suffix)})
            {
                using var file=new ImageSource(path);
                var tail=new byte[Bs];
                file.Read(startAt+length-Bs,tail);
                Require(file.Length==stored && tail[^1]==marker && !tail.AsSpan(0,Bs-1).ContainsAnyExcept((byte)0) &&
                    Allocated(path)<32L<<20,"exact last page without expansion");
            }
        }
        Console.WriteLine($"PASS  {count-start} partial copy band checks");
    }
}

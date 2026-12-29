using Apfs.Core;
using Apfs.Device;
using Apfs.Mount;
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    const int MiB=1<<20,Bs=4096;
    const long WideBytes=12_000_000_000_000L,WideStart=(8L<<30)+MiB,WideLength=WideBytes-WideStart-MiB;

    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool DeviceIoControl(SafeFileHandle h,uint code,IntPtr input,uint length,
        IntPtr output,uint outLength,out uint used,IntPtr overlap);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    static extern uint GetCompressedFileSizeW(string path,out uint high);

    static long Allocated(string name)
    {
        uint low=GetCompressedFileSizeW(name,out uint high);
        if(low==uint.MaxValue && Marshal.GetLastWin32Error()!=0)throw new Win32Exception();
        return ((long)high<<32)|low;
    }

    // Start with the known small fixture and move the virtual file-system
    // nodes and all ordinary extents to physical addresses above 2^31 blocks.
    static void WriteWideImage(SafeFileHandle handle,byte[] demo,byte[] gpt,int sector)
    {
        long blocks=WideLength/Bs;
        long shift=blocks-demo.Length/Bs;
        Require(shift>int.MaxValue,"large APFS block numbers");
        Span<byte> Page(int i)=>demo.AsSpan(Bs*i,Bs);
        foreach(int i in new[]{0,2})
        {
            var header=Page(i);
            WriteInt64LittleEndian(header[40..],blocks);
            FixtureChecksum(header);
        }
        var map=Page(24);
        int changed=0;
        for(int i=0;i<ReadUInt32LittleEndian(map[36..]);i++)
        {
            int at=Bs-40-ReadUInt16LittleEndian(map[(58+4*i)..])+8;
            int addr=checked((int)ReadInt64LittleEndian(map[at..]));
            Require(addr is >=28 and <128,"only move fixture nodes");
            WriteInt64LittleEndian(map[at..],addr+shift);
            var leaf=Page(addr);
            if(ReadUInt16LittleEndian(leaf[34..])!=0)continue;
            int keys=56+ReadUInt16LittleEndian(leaf[42..]);
            for(int j=0;j<ReadUInt32LittleEndian(leaf[36..]);j++)
            {
                int slot=56+8*j;
                int key=keys+ReadUInt16LittleEndian(leaf[slot..]);
                if((ReadUInt64LittleEndian(leaf[key..])>>60)!=8)continue;
                int pos=Bs-ReadUInt16LittleEndian(leaf[(slot+4)..])+8;
                long old=ReadInt64LittleEndian(leaf[pos..]);
                if(old==0)continue;
                Require(old is >=128 and <1024,"known fixture extents");
                WriteInt64LittleEndian(leaf[pos..],old+shift);
                changed++;
            }
            FixtureChecksum(leaf);
        }
        FixtureChecksum(map);
        Require(changed>10,"extents moved");
        // Both real GPTs are read and CRC-checked by the lab bridge.
        long sectors=WideBytes/sector;
        int rows=16384/sector;
        var table=gpt.AsSpan(2*sector,16384);
        WriteInt64LittleEndian(table[32..],WideStart/sector);
        WriteInt64LittleEndian(table[40..],(WideStart+WideLength)/sector-1);
        table.CopyTo(gpt.AsSpan(gpt.Length-sector-16384));
        foreach(bool first in new[]{true,false})
        {
            var page=gpt.AsSpan(first?sector:gpt.Length-sector,sector);
            WriteInt64LittleEndian(page[24..],first?1:sectors-1);
            WriteInt64LittleEndian(page[32..],first?sectors-1:1);
            WriteInt64LittleEndian(page[48..],sectors-2-rows);
            WriteInt64LittleEndian(page[72..],first?2:sectors-1-rows);
            WriteUInt32LittleEndian(page[88..],Bytes.Crc32(table));
            WriteUInt32LittleEndian(page[16..],0);
            WriteUInt32LittleEndian(page[16..],Bytes.Crc32(page[..92]));
        }
        RandomAccess.Write(handle,gpt.AsSpan(0,sector*2+16384),0);
        RandomAccess.Write(handle,gpt.AsSpan(gpt.Length-sector-16384),WideBytes-sector-16384);
        RandomAccess.Write(handle,demo.AsSpan(0,28*Bs),WideStart);
        RandomAccess.Write(handle,demo.AsSpan(28*Bs),WideStart+shift*Bs+28*Bs);
        RandomAccess.FlushToDisk(handle);
    }

    internal static async Task WideCheck(string artifacts)
    {
        string sample=Path.GetFullPath(Path.Combine(artifacts,"sample"));
        string path=Path.Combine(sample,"GptWide.tmp");
        for(DirectoryInfo? d=new(sample);d!=null;d=d.Parent)
            Require((d.Attributes&FileAttributes.ReparsePoint)==0,"ordinary lab path only");
        var drive=new DriveInfo(Path.GetPathRoot(sample)!);
        Require(drive.DriveType==DriveType.Fixed && drive.DriveFormat=="NTFS" && drive.AvailableFreeSpace>256L*MiB,
            "Capped sparse test needs a local NTFS test directory");
        byte[] original=File.ReadAllBytes(Path.Combine(sample,"Demo.apfs"));
        using var baseImage=new BufferSource(original);
        var known=Open(baseImage);
        foreach(int sector in new[]{512,4096})
        {
            var target=TestTarget(sector) with {DiskNumber=62544,DiskSize=WideBytes,Offset=WideStart,Size=WideLength};
            char letter=TemporaryLetter();
            // CreateNew only, no file deletion by path. The OS releases this
            // private test file on last handle close, including on failure.
            using(var h=File.OpenHandle(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.Read|FileShare.Delete,
                FileOptions.DeleteOnClose|FileOptions.RandomAccess))
            {
                const uint SetSparse=0x900c4;
                if(!DeviceIoControl(h,SetSparse,IntPtr.Zero,0,IntPtr.Zero,0,out _,IntPtr.Zero))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                Require(File.GetAttributes(h).HasFlag(FileAttributes.SparseFile),"must be sparse before extension");
                var metadata=(byte[])original.Clone();
                // The high unused tail would otherwise be all zero, so an
                // accidental wrap into an empty sparse range could pass.
                new Random(174031).NextBytes(metadata.AsSpan(metadata.Length-2*MiB));
                WriteWideImage(h,metadata,File.ReadAllBytes(Path.Combine(sample,$"Gpt{sector}.img")),sector);
                long allocated=Allocated(path);
                Require(allocated is >0 and <16*MiB && RandomAccess.GetLength(h)==WideBytes,"bounded physical allocation");
                using var bridge=await PartitionSource.LabAsync(target,artifacts);
                byte[] tail=new byte[MiB+13];
                bridge.Read(WideLength-tail.Length-731,tail);
                Require(tail.AsSpan().SequenceEqual(metadata.AsSpan(metadata.Length-tail.Length-731,tail.Length)),
                    "large offset crossing one request boundary");
                bridge.Read(WideLength-137,tail.AsSpan(0,137));
                Require(tail.AsSpan(0,137).SequenceEqual(metadata.AsSpan(metadata.Length-137)),"last unaligned sector");
                var c=Open(bridge);
                Require(c.Stats==known.Stats && c.Capacity==WideLength && !c.Log.Partial,"full high-address catalog");
                using var disk=DriveMount.Start(c,letter);
                disk.Check();
                Require(new DriveInfo(disk.Root).TotalSize==WideLength,"full 64-bit capacity reported by Windows");
                foreach(var file in known.Root.Descendants().Where(e=>e.Readable))
                {
                    string mounted=Path.Combine(disk.Root,file.Path.TrimStart('\\'));
                    Require(known.ComputeHash(file).Equals(Digest(mounted),StringComparison.OrdinalIgnoreCase),"mapped file");
                }
                Require(disk.Counters.Errors==0,"no large-offset provider errors");
                Console.WriteLine($"PASS  {WideBytes:N0} bytes logical, {allocated:N0} bytes allocated, {sector} B sectors, all 11 Windows digests");
            }
            Require(SpinWait.SpinUntil(()=>!File.Exists(path) && DriveLetters.Free(letter),5000),"release sparse fixture and mount");
        }
    }
}

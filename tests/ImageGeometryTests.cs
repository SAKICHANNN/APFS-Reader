using Apfs.Reader;
using Apfs.Reader.Images;
using System.Security.Cryptography;
using System.Text.Json;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ImageGeometryTests(string root)
    {
        const int block=4096,record=4+block;
        int start=count;
        string folder=Directory.CreateDirectory(Path.Combine(root,"scratch","geom-apfs-"+
            Guid.NewGuid().ToString("N"))).FullName;
        Console.WriteLine("GEO  "+Path.GetFileName(folder));
        var vectors=new List<object>();
        var sizes=NativeImages.SizesMiB;
        Require(sizes.Count>0 && sizes.Distinct().Count()==sizes.Count,"distinct geometry profiles");
        // Each allocated data page contains a nonzero byte, including both
        // short final pages. Fresh() fixes the UUIDs, volume label and clock.
        static byte[] Body(int length)=>Enumerable.Range(0,length)
            .Select(i=>(byte)(1+(i*47+i/block*31)%255)).ToArray();
        var data=new Dictionary<ulong,byte[]>
        {
            [18]=[],[19]=Body(block+11),[20]=Body(2*65536+19)
        };
        FreshItem[] items=[NewItem(16,2,"records"),NewItem(17,16,"parts"),
            NewItem(18,2,"empty.txt",0),NewItem(19,16,"odd.dat",data[19].Length),
            NewItem(20,17,"cross.bin",data[20].Length)];
        int Read(ulong id,long at,Span<byte> dest)
        {
            data[id].AsSpan(checked((int)at),dest.Length).CopyTo(dest);
            return dest.Length;
        }
        int payload=data.Values.Sum(b=>(b.Length+block-1)/block);
        long budget=8L<<20;
        foreach(int mib in sizes)
        {
            using var image=Fresh(mib,items,Read);
            int pages=image.MetadataPages+payload;
            budget-=(long)pages*record;
            Require(budget>=0 && image.Length==(long)mib<<20 && image.UsedBytes%block==0 &&
                image.UsedBytes>=pages*block && image.UsedBytes<=image.Length-2*block,"bounded layout "+mib);
            var tree=InspectFresh(image);
            var entries=tree.Root.Descendants().ToDictionary(e=>e.ObjectId);
            Require(entries.Count==items.Length && tree.Volume.FileCount==3 &&
                tree.Volume.DirectoryCount==2 && tree.Volume.Uuid==image.VolumeUuid,"geometry catalog "+mib);
            var files=new List<object>();
            foreach(var item in items)
            {
                var entry=entries[item.Id];
                Require(entry.OriginalName==item.Name && entry.Parent!.ObjectId==item.Parent &&
                    entry.IsFolder==item.Folder && !entry.Renamed,"geometry name "+item.Id);
                if(item.Folder)continue;
                var bytes=data[item.Id];
                Require(entry.Readable && entry.Length==bytes.Length &&
                    Contents(tree,entry.Path).AsSpan().SequenceEqual(bytes),"geometry contents "+entry.OriginalPath);
                files.Add(new{entry.OriginalPath,Size=bytes.Length,SHA256=Convert.ToHexString(SHA256.HashData(bytes))});
            }
            var buffer=new byte[block+37];
            tree.Read(entries[20],65536-13,buffer);
            Require(buffer.AsSpan().SequenceEqual(data[20].AsSpan(65536-13,buffer.Length)),"64 KiB boundary "+mib);

            // The planner bounds every metadata page and payload range by
            // UsedBytes. Check the expected nonzero page count independently
            // of the free-space result, then sample the unallocated suffix.
            string name=FormattableString.Invariant($"{mib}.pages");
            string path=Path.Combine(folder,name);
            var page=buffer.AsSpan(0,block);
            using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                byte[] header=new byte[4];
                for(long offset=0;offset<image.UsedBytes;offset+=block)
                {
                    page.Fill(0xad);
                    image.Read(offset,page);
                    if(!page.ContainsAnyExcept((byte)0))continue;
                    if(output.Position>=(long)pages*record)throw new InvalidDataException("Extra nonzero page.");
                    WriteUInt32LittleEndian(header,checked((uint)(offset/block)));
                    output.Write(header);
                    output.Write(page);
                }
                Require(output.Position==(long)pages*record,"all metadata and payload pages in used prefix "+mib);
                output.Flush(true);
            }
            var random=new Random(mib);
            for(int i=0;i<34;i++)
            {
                long offset=i switch
                {
                    0=>image.UsedBytes,1=>image.Length-buffer.Length,
                    _=>random.NextInt64(image.UsedBytes,image.Length-buffer.Length+1)
                };
                buffer.AsSpan().Fill(0xcd);
                image.Read(offset,buffer);
                Require(!buffer.AsSpan().ContainsAnyExcept((byte)0),"nonzero free space "+mib+" at "+offset);
            }

            // Decode the actual transfer file before publishing its digest.
            byte[] encoded=File.ReadAllBytes(path);
            long last=-1;
            for(int pos=0;pos<encoded.Length;pos+=record)
            {
                long offset=(long)ReadUInt32LittleEndian(encoded.AsSpan(pos))*block;
                Require(offset>last && offset<image.UsedBytes,"ascending page in range "+mib);
                image.Read(offset,page);
                Require(page.ContainsAnyExcept((byte)0) && page.SequenceEqual(encoded.AsSpan(pos+4,block)),
                    "page round trip "+offset);
                last=offset;
            }
            Require(encoded.Length==pages*record,"vector size "+mib);
            vectors.Add(new{Pages=name,SHA256=Convert.ToHexString(SHA256.HashData(encoded)),Bytes=image.Length,
                image.UsedBytes,PageCount=pages,Files=files});
        }
        string index=Path.Combine(folder,"index.json");
        using(var stream=new FileStream(index,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            JsonSerializer.Serialize(stream,new{BlockSize=block,Vectors=vectors});
        Console.WriteLine("index.json  "+Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(index))));
        Console.WriteLine($"PASS  {vectors.Count} APFS geometry vectors, {count-start} checks");
    }
}

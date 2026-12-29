using Apfs.Reader.Images;
using Apfs.Core;
using Apfs.Mount;
using System.Security.Cryptography;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    const ulong FreshTime=1770000000123456700;
    static FreshItem NewItem(ulong id,ulong parent,string name,long length=-1)
        =>new(id,parent,name,length<0,Math.Max(0,length),FreshTime,FreshTime+100,FreshTime+200,FreshTime+300);

    static FreshImage Fresh(int mib,IEnumerable<FreshItem> items,FreshRead read)
        =>new(mib,Guid.Parse("486AE0B0-B2D4-48AA-8AF0-D0EE84286D7B"),Guid.Parse("51FDA764-883D-4E07-8D48-C58482CC29F1"),
            "Windows 交换卷",FreshTime+1000,items,read);

    static Catalog InspectFresh(FreshImage image)
    {
        var box=new Container(image);
        var view=box.OpenBest();
        var tree=view.Read(view.Volumes.Single());
        var space=view.CheckSpace(tree);
        Require(box.Latest.Xid==1 && view.Volumes.Count==1 && tree.Volume.Xid==1 && !tree.Partial &&
            !tree.NeedsAttention && tree.VolumeSpace.Consistent && tree.Allocations is {Complete:true,Conflicts:0,Unchecked:0} &&
            space is {Complete:true,Consistent:true,BlockedStreams:0,CountMismatches:0} &&
            space.ReportedFreeBytes==image.Length-image.UsedBytes && space.CountedFreeBytes==space.ReportedFreeBytes,
            "fresh layout nx/volume/stream allocations "+image.Length+" "+space);
        tree.Verify();
        return tree;
    }
    static string Materialize(FreshImage image,string target)
    {
        // Only a fresh file in a per-run test directory. Never accept an existing output.
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream=new FileStream(target,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        var portion=new byte[256*1024+37];
        while(stream.Position<image.Length)
        {
            var p=portion.AsSpan(0,(int)Math.Min(portion.Length,image.Length-stream.Position));
            p.Fill(0x7b);
            image.Read(stream.Position,p);
            stream.Write(p);
            sha.AppendData(p);
        }
        stream.Flush(true);
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    public static void LabFreshImageTests(string root)
    {
        int start=count;
        string folder=Directory.CreateDirectory(Path.Combine(root,"scratch","fresh-apfs-"+Guid.NewGuid().ToString("N"))).FullName;
        Console.WriteLine("FRESH  "+Path.GetFileName(folder));
        static int NoData(ulong _,long at,Span<byte> dest)=>throw new InvalidOperationException("unexpected data read");
        foreach(int mib in new[]{4,16,64,128,192,512,1024,4096,16384,65536})
        {
            using var image=Fresh(mib,[],NoData);
            var tree=InspectFresh(image);
            Require(tree.Root.Children.Count==0 && image.MetadataPages<64,"empty volume");
            if(mib==4)Console.WriteLine("empty.apfs  "+Materialize(image,Path.Combine(folder,"empty.apfs")));
        }
        static int Pattern(ulong id,long at,Span<byte> dest)
        {
            for(int i=0;i<dest.Length;i++)dest[i]=(byte)(((ulong)(at+i)*17+id*31)%251);
            return dest.Length;
        }
        foreach(int files in new[]{3,900})
        {
            var items=new List<FreshItem>{NewItem(16,2,"相册与笔记"),NewItem(17,16,"Empty"),NewItem(18,16,"春天 📝")};
            for(int i=0;i<files;i++)
                items.Add(NewItem((ulong)(19+i),18,i==0?"海岸日记.txt":i==1?"large.bin":$"记录-{i:D4}.dat",
                    i==0?0:i==1?196645:i%13==0?4096:33+i));
            using var image=Fresh(files==3?4:16,items,Pattern);
            string name=files==3?"simple.apfs":"trees.apfs";
            string digest=Materialize(image,Path.Combine(folder,name));
            Console.WriteLine(name+"  "+digest);
            var tree=InspectFresh(image);
            var entries=tree.Root.Descendants().ToDictionary(e=>e.ObjectId);
            Require(entries.Count==items.Count,"fresh catalog count");
            var expected=new List<object>();
            foreach(var item in items)
            {
                var e=entries[item.Id];
                Require(e.OriginalName==item.Name && e.Parent!.ObjectId==item.Parent && e.IsFolder==item.Folder,
                    "fresh drec "+item.Id);
                if(item.Folder)continue;
                byte[] bytes=new byte[item.Length];
                Pattern(item.Id,0,bytes);
                string hash=Convert.ToHexString(SHA256.HashData(bytes));
                Require(e.Readable && e.Length==item.Length && tree.ComputeHash(e).Equals(hash,StringComparison.OrdinalIgnoreCase),
                    "fresh data "+item.Id);
                expected.Add(new{e.OriginalPath,Size=e.Length,SHA256=hash});
            }
            using var receipt=new FileStream(Path.Combine(folder,name+".json"),FileMode.CreateNew,FileAccess.Write);
            JsonSerializer.Serialize(receipt,new{Image=name,SHA256=digest,Files=expected});
        }
        using(var sparse=Fresh(65536,[NewItem(16,2,"movie.mxf",(4L<<30)+3)],Pattern))
        {
            var tree=InspectFresh(sparse);
            var file=tree.Root.Children.Single();
            var bytes=new byte[83];
            var control=new byte[83];
            long at=file.Length-bytes.Length;
            tree.Read(file,at,bytes);
            Pattern(file.ObjectId,at,control);
            Require(bytes.SequenceEqual(control),"above 4 GiB payload addressing");
        }
        Reject<InvalidDataException>(()=>Fresh(4,[NewItem(16,2,"full",4L<<20)],Pattern),"no room");
        Reject<ArgumentOutOfRangeException>(()=>Fresh(31,[],NoData),"unknown geometry");
        using(var fault=Fresh(4,[NewItem(16,2,"failed.bin",10)],(_,_,_)=>9))
        {
            var buf=new byte[fault.Length];
            buf.AsSpan().Fill(1);
            Reject<EndOfStreamException>(()=>fault.Read(0,buf),"short image read");
            Require(!buf.AsSpan().ContainsAnyExcept((byte)0),"no partial result");
        }
        Console.WriteLine("PASS  "+(count-start)+" fresh APFS image checks");
    }
}

using System.Security.Cryptography;
using System.Text;
using Apfs.Core;
using Apfs.Reader.Images;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    static byte[] ExistingFixture(bool fold)
    {
        string leaf=fold?"case_insensitive.img":"case_sensitive.img";
        using var source=new ImageSource(Path.GetFullPath(Path.Combine("artifacts","fixtures",leaf)));
        Require(source.Length==4194304,"public APFS sample size");
        var image=new byte[checked((int)source.Length)];
        source.Read(0,image);
        Require(Convert.ToHexStringLower(SHA256.HashData(image))==(fold?
            "2e4275103da21cd40777c16679ce66d55ecc7d7ebce3a3a5edd873415860bb34":
            "8e7ae7cb2b6d27c48f465635d000aa4a5004cbc21cf5777b681f7369c414ccc2"),"public APFS sample identity");
        return image;
    }

    public static void ExistingNames()
    {
        foreach(bool fold in new[]{false,true})
        {
            var image=ExistingFixture(fold);
            using var src=new BufferSource(image);
            var selection=new Container(src).OpenBest();
            var volume=selection.Volumes.Single();
            Require(volume.Incompatible==(fold?1UL:8UL),"sample name flags");
            var policy=fold?CatalogNames.Unicode9Folded:CatalogNames.Unicode9;
            var wrong=fold?CatalogNames.Unicode9:CatalogNames.Unicode9Folded;
            byte[] Page(ulong at)=>image.AsSpan(checked((int)at*4096),4096).ToArray();
            var map=ImageTree.Decode(ImageTreeKind.ObjectMap,194,4,new Dictionary<ulong,byte[]>{{194,Page(194)}});
            var pages=map.Records.ToDictionary(r=>ReadUInt64LittleEndian(r.Key),
                r=>Page(ReadUInt64LittleEndian(r.Value.AsSpan(8))));
            var tree=ImageTree.Decode(ImageTreeKind.Catalog,1028,4,pages,names:policy);
            Reject<InvalidDataException>(()=>ImageTree.Decode(ImageTreeKind.Catalog,1028,4,pages,names:wrong),
                "the micro sign distinguishes these two catalogs");
            var rows=tree.Records;
            var links=rows.Where(r=>ReadUInt64LittleEndian(r.Key)>>60==9).ToArray();
            Require(links.Length==46,"all original names");
            foreach(var row in links)
            {
                string name=Encoding.UTF8.GetString(row.Key.AsSpan(12,row.Key.Length-13));
                ulong parent=ReadUInt64LittleEndian(row.Key)&((1UL<<60)-1);
                Require(ImageTree.DirectoryKey(parent,name,policy).AsSpan().SequenceEqual(row.Key),
                    "preserve exact spelling and regenerate the stored directory hash");
            }
            var plan=ImageTree.Plan(ImageTreeKind.Catalog,rows.Reverse(),tree.LongestKey,tree.LongestValue,names:policy);
            var encoded=plan.Encode(5,[1028,1030,1031,1032]);
            var round=ImageTree.Decode(ImageTreeKind.Catalog,1028,5,encoded,names:policy).Records;
            Require(round.Length==129 && round.Length==rows.Length && rows.Zip(round).All(p=>
                p.First.Key.AsSpan().SequenceEqual(p.Second.Key) && p.First.Value.AsSpan().SequenceEqual(p.Second.Value)),
                "preserve every catalog record after reordering and rebuilding");
            Console.WriteLine($"PASS  {policy} {links.Length} stored directory keys, {round.Length} catalog records");
        }
    }
}

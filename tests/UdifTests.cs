using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
namespace Apfs.Tests;

internal static partial class Suite
{
    const string SameUdif="0786ad1fdcba31a3f03ee80eb1d6e8c7ee2f4647a2b4b6f1855c9fe0719784de";
    const string FixtureFile="ff366805e19cc3d7267aad3345abf545db805c00cb202387b0c3099885fb4cdb";
    static readonly (string Name,string Digest)[] UdifExamples=[
        ("test","a82709e4983e2aa5b51f83dc4de78236a01a225c9df1fe3c376f5b210f8e1a9e"),
        ("raw","2deccfded5012b341726df88ea00d71e4ac6b8fbf93bf157885269b42d61b910"),
        ("gpt","8a091a4d2f9ad790315d88e3666d81c71a674736e827e0b8410eb257d0a38724"),
        ("zlib-compressed","308bcbc833f18ef17c01a3e6798c6de475329710168bd5d3d1cf89f9501b8930"),
        ("compression-raw",SameUdif),("compression-zlib",SameUdif),
        ("compression-adc",SameUdif),("compression-lzfse",SameUdif),("compression-bz2",SameUdif)
    ];

    internal static void UdifCases(string root,bool mount)
    {
        UdifFailures(root);
        var dir=Path.Combine(root,"udif-tests");
        foreach(var (name,sha) in UdifExamples)
        {
            using var image=new ImageSource(Path.Combine(dir,name+".dmg"));
            using var src=(UdifSource)UdifSource.Open(image,default);
            var info=src.Details;
            Require(info.MasterVerified && info.Tables==info.TablesWithCrc && info.LogicalBytes is >0 and <=12000000 &&
                info.StoredBytes==image.Length && info.LogicalBytes==src.Length,name+" image metadata");
            var data=new byte[src.Length];
            src.Read(0,data);
            Require(Convert.ToHexStringLower(SHA256.HashData(data))==sha,name+" full-image logical digest");
            var report=ImageVerification.Run(src,default,null);
            using var fileBytes=File.OpenRead(image.PathName);
            Require(report.StoredSha256==Convert.ToHexStringLower(SHA256.HashData(fileBytes)) &&
                report.LogicalSha256==sha && report.TablesVerified==info.Tables && report.Dmg==info &&
                report.StoredCrcVerified==(name!="test") && report.LogicalBytesWithCrc>0 &&
                report.LogicalBytesWithCrc<=src.Length,name+" stored and logical CRC and SHA-256");
            Parallel.For(0,128,new ParallelOptions{MaxDegreeOfParallelism=4},i=>
            {
                var random=new Random(i);
                var index=i==125?0:i>=126?data.Length-1:random.Next(data.Length);
                var segment=new byte[Math.Min(data.Length-index,random.Next(65537))];
                src.Read(index,segment);
                Require(data.AsSpan(index,segment.Length).SequenceEqual(segment),name+" random read");
            });
            src.Read(src.Length,Span<byte>.Empty);
            Reject<InvalidDataException>(()=>src.Read(src.Length,new byte[1]),"image EOF");
            Console.WriteLine($"PASS  {name} {src.Length:N0} bytes, whole SHA-256 + unaligned ranges");
        }
        string path=Path.Combine(dir,"test.dmg");
        using var session=Session.Image(path);
        var view=session.Inspect(session.Layout.Single());
        Require(view.Container.Checkpoints.Count==4 && view.Selection.Checkpoint.Xid==4 &&
            session.ImageInfo is {Tables:7,MasterVerified:true,HasStoredCrc:false},"DMG GPT and checkpoint scope");
        var c=session.Read(view,view.Selection.Volumes.Single());
        var file=c.Find("README.md")!;
        var attr=file.Attributes.Single();
        Require(file is {Readable:true,Length:2677} && attr is {Readable:true,Name:"com.apple.provenance",Length:11} &&
            c.ComputeHash(file)==FixtureFile && session.CheckSpace().Consistent,"APFS read from compressed image");
        Require(c.ComputeHash(file,attribute:attr)=="a211b5bd3e21bf030135e79c9a71f5b2fdb4964f08390950c79c9459b07fb5ae",
            "DMG xattr matches standalone expansion");
        var verified=session.CheckImage();
        Require(session.ImageCheck==verified && verified.LogicalSha256==UdifExamples[0].Digest &&
            session.ImageFileBytes==verified.StoredBytes,"APFS image verification");
        Console.WriteLine($"PASS  direct APFS read, attribute SHA-256 {c.ComputeHash(file,attribute:attr)}");
        if(mount)
        {
            char letter=TemporaryLetter();
            using(var disk=session.Attach(letter))
            {
                disk.Check();
                Reject<InvalidOperationException>(()=>session.CheckImage(),"cannot scan a mounted image");
                Require(Digest(Path.Combine(disk.Root,"README.md")).Equals(FixtureFile,StringComparison.OrdinalIgnoreCase),
                    "Windows direct compressed file digest");
                Require(Directory.GetFiles(disk.Root).Length==1 && disk.Counters.Errors==0,"Windows listing");
            }
            Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),4000),"DMG letter released");
            Console.WriteLine("PASS  external GPT APFS DMG mounted directly and verified through Windows");
        }
        Console.WriteLine($"PASS  {count:N0} compressed image checks");
    }
}

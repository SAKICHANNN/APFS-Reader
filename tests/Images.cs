using Apfs.Core;
using System.Text;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void Run(string root,bool external)
    {
        var sw=System.Diagnostics.Stopwatch.StartNew();
        DecoderCases();
        Demo(Path.Combine(root,"sample"));
        GapCases(Path.Combine(root,"sample"));
        ListingOrder(Path.Combine(root,"sample"));
        VersionCases(Path.Combine(root,"sample"));
        IndexGuards(Path.Combine(root,"sample"));
        ExtentOwnerTests(root);
        SpaceManagerIdentityTests(File.ReadAllBytes(Path.Combine(root,"sample","DemoTimeline.apfs")));
        LinkEvidenceProbe(root,external);
        LinkDigestChecks(root);
        if(external)
        {
            AllocationCases(Path.Combine(root,"sample"));
            var dir=Path.Combine(root,"fixtures");
            AliasGuards(dir);
            SpaceCases(dir);
            foreach(var name in new[]{"case_sensitive","case_insensitive","case_sensitive_beta","case_insensitive_beta","jhfs_converted"})
            {
                using var img=new ImageSource(Path.Combine(dir,name+".img"));
                var cat=Open(img);
                bool beta=name.EndsWith("_beta",StringComparison.Ordinal);
                bool shortRead=name=="jhfs_converted";
                Require(cat.Allocations is {Complete:true,Conflicts:0,Unchecked:0} &&
                    cat.Allocations.Matched==(beta?6:shortRead?11:9),"extent ownership "+name);
                Require(cat.Volume.CaseSensitive==name.StartsWith("case_sensitive",StringComparison.Ordinal),"case behavior "+name);
                Require(cat.Log.Partial==shortRead && !cat.Historical && !cat.Faulted,"severity "+name);
                Require(cat.Stats.UnreachableFiles==0 && cat.Stats.ReadableFiles==cat.Stats.VisibleFiles,"complete file list "+name);
                var hardlink=cat.Find("hardlink")!;
                var file=cat.Find("dir/file")!;
                Require(file.ObjectId==hardlink.ObjectId && cat.ComputeHash(file)==cat.ComputeHash(hardlink),"hard link");
                Require(ReferenceEquals(file.Data,hardlink.Data) && ReferenceEquals(file.Attributes,hardlink.Attributes),"hard link storage shared");
                Require(file.Inode is {LinkCount:2} && file.VisibleNames==2 && !file.LinkCountDiffers &&
                    file.FileNames.Contains(hardlink) && ReferenceEquals(file.Inode,hardlink.Inode) &&
                    cat.Stats.MultiNameFiles>0 && cat.Stats.DistinctVisibleFiles==cat.Stats.RegularInodes,
                    $"source link identity on {name}: reported {file.Inode?.LinkCount}, found {file.VisibleNames}");
                Require(Encoding.UTF8.GetString(Contents(cat,"dir/file"))=="\uf8ff File System\n","text "+name);
                Require(Contents(cat,"empty").Length==0,"empty");
                var fork=cat.Find("dir/resourcefork")!;
                Require(fork.Length==0 && fork.Resource is {Readable:true,Length:19},"separate resource fork");
                byte[] data=new byte[19];
                cat.Read(fork,0,data,fork.Resource);
                Require(data.AsSpan().SequenceEqual("Resource fork data\n"u8),"read resource fork");
                Reject<ArgumentException>(()=>cat.Read(file,0,data,fork.Resource),"cross-file resource read");
                var attrFile=cat.Find("dir/xattr-large")!;
                var attr=attrFile.Attributes.Single(a=>a.Name=="xattr-large");
                Require(attr.Allocation==AllocationCheck.Matched,"external attribute owner "+name);
                string actual=cat.ComputeHash(attrFile,attribute:attr);
                Require(actual==(beta?"dd4e6730520932767ec0a9e33fe19c4ce24399d6eba4ff62f13013c9ed30ef87":
                    "a11c957142c3fd8ebf2bee1ed0cf184a246033a3874d060acd28c319b323466e"),"large attribute "+actual);
                Require(cat.Find("dir/xattr-dir")!.Attributes.Any(a=>a.Name=="xattr-dir"),"directory attribute");
                Require(cat.Find("symlink-dir")?.Kind==EntryKind.SymbolicLink && cat.Find("symlink-dir/file")==null,"symlinks");
                foreach(string codec in beta?new[]{"zlib"}:new[]{"zlib","lzvn","lzfse"})
                {
                    string p="dir/compressed-"+codec;
                    var x=cat.Find(p+"-xattr")!;var f=cat.Find(p+"-fork")!;
                    Require(cat.ComputeHash(x)=="053910dca30fb4cdeff4b5cfbbb20fcc5bb0af5c7b56409e7082e06503a35988",p+" xattr");
                    Require(cat.ComputeHash(f)=="5f46d97f947137dcf974fc19914c547acd18fcdb25124c846c1100f8b3fbca5f",p+" fork");
                    Ranges(cat,f,Contents(cat,p+"-fork"),32);
                }
                Console.WriteLine($"PASS  {name}   {cat.Stats.ReadableFiles} readable file paths");
            }
            foreach(var name in new[]{"encrypted","jhfs_encrypted"})
            {
                using var img=new ImageSource(Path.Combine(dir,name+".img"));
                var select=new Container(img).OpenBest();
                var vol=select.Volumes.Single();
                Require(vol.Unsupported?.Contains("加密")==true,"encrypted recognition");
                Reject<NotSupportedException>(()=>select.Read(vol),"locked volume");
                Console.WriteLine($"PASS  {name} declined");
            }
            using(var img=new ImageSource(Path.Combine(dir,"corrupt.img")))
            {
                var c=new Container(img);
                var selection=c.OpenBest();
                var tree=selection.Read(selection.Volumes.Single());
                Require(c.Latest.Xid==304 && selection.Checkpoint.Xid==302 && selection.Historical &&
                    tree.NeedsAttention && tree.Historical && tree.Log.Count("checkpoint.fallback")==1 &&
                    tree.Log.Count("checkpoint.invalid")==1,"visible fallback on damaged container metadata");
                Console.WriteLine("PASS  corrupt checkpoints 304 and 303 skipped, 302 marked historical");
            }
            using(var img=new ImageSource(Path.Combine(dir,"large.img")))
            {
                var cat=Open(img);
                var f=cat.Find("yomomma.bin")!;
                Require(f.Length==512L*1024*1024,"large length");
                var first=new byte[512];
                cat.Read(f,0,first);
                Require(first.All(v=>v==0x67),"first block");
                Require(cat.ComputeHash(f)=="80b5d502bd85aec3ca3f70fb29f81cb5682784a7f6ae46ddf6ea8bec407ccfc0","512 MiB multi-extent file");
                Console.WriteLine("PASS  512 MiB multi-extent hash");
            }
            Probe.Snapshots(Path.Combine(dir,"snapshot.img"));
            SnapshotPairs(Path.Combine(dir,"snapshot.img"));
        }
        Console.WriteLine($"PASS  {count:N0} checks, {sw.Elapsed}.");
    }
}

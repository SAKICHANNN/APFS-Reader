using System.Buffers.Binary;
using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Export;
using Apfs.Mount;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    const string PublicFileLogical="8d69c0da529d1b36f88fc22accece91f0d79a0f273638e79a07f88d72bcd0323";
    const string TimelineLogical="f66c3127dc608c90241feaf477c80bb14ba52d1668c42ede1a6e1c2adabb26d7";
    const string DualLogical="62c8f909370cb4382a569b3e393e3e998f973efe03ab2e89b915cf66d18fff06";
    internal static void SparseChecks(string root,bool mount)
    {
        SparseExtensionChecks(root);
        string folder=Path.Combine(root,"sparse-cases");
        string scratch=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(folder,Guid.NewGuid().ToString("N")))).FullName;
        string published=Path.Combine(root,"sparse-tests","sparseimage","hfsplus.sparseimage");
        string multi=Path.Combine(root,"sparse-tests","sparsebundle","hfsplus.sparsebundle");
        using(var packed=new SparseBundle(multi))
        {
            var check=ImageVerification.Run(packed,default,null);
            Require(check.StoredSha256=="19e7a3f0891e43c7dcdc518bb83322199dd2b45d67f20020fe77aa11cee7fe82" &&
                check.LogicalSha256=="cb48bcbc19635f7b8c0ccc58da376eac0a309cc12c83c9e2a942acbaf20418c3" &&
                check.Sparse is {Directory:true,HasBackup:true,LogicalBands:1,SuppliedBands:1,ZeroBytes:0,
                    BandBytes:8388608,LogicalBytes:4194304,StoredBytes:4195292},"public sparsebundle vector");
            Console.WriteLine("PASS  public SPARSEBUNDLE last partial band, HFS+ bytes only");
        }
        using(var raw=new ImageSource(published))
        using(var wrapper=SparseFile.Detect(raw,default)!)
        {
            var info=ImageVerification.Run(wrapper,default,null);
            Require(info.StoredSha256=="7f4b3c7300e3aa742dd7d6160540897604c500ba5b9eb2e1efa42c0ca7e692b9" &&
                info.LogicalSha256==PublicFileLogical && info.Sparse is {Directory:false,SuppliedBands:4,LogicalBands:4,
                    BandBytes:1048576,ZeroBytes:0,LogicalBytes:4194304},"independent Keramics single-file vector");
            Console.WriteLine("PASS  public SPARSEIMAGE 1,4,2,3 mappings, HFS+ payload used only as a byte oracle");
        }
        CheckSparseWrapper(root,"Timeline","DemoTimeline.apfs",TimelineLogical,8,3670016,mount,false);
        CheckSparseWrapper(root,"Dual","Dual.img",DualLogical,12,9699328,mount,false);
        CheckSparseWrapper(root,"Timeline","DemoTimeline.apfs",TimelineLogical,8,3670016,mount,true);
        CheckSparseWrapper(root,"Dual","Dual.img",DualLogical,12,9699328,mount,true);
        NegativeSparseFile(folder,scratch);
        BadBundleLayouts(scratch);
        ChangingBundle(folder,scratch,mount);
        IdleBundles(folder,scratch,mount);
        LargeBundle(scratch);
        Console.WriteLine($"PASS  sparse image coverage, {count:N0} checks");
    }

    static void CheckSparseWrapper(string root,string name,string plain,string sha,int supplied,long holes,bool mount,bool bundle)
    {
        bool timeline=plain=="DemoTimeline.apfs";
        string path=Path.Combine(root,"sparse-cases",name+(bundle?".sparsebundle":".sparseimage"));
        byte[] content=File.ReadAllBytes(Path.Combine(root,"sample",plain));
        Require(Convert.ToHexStringLower(SHA256.HashData(content))==sha,"fixed original image");
        using var input=OpenSparseInput(path,bundle);
        var info=input.Details;
        Require(info.Directory==bundle && input.Length==content.Length && info.LogicalBytes==content.Length &&
            info.SuppliedBands==supplied && info.AbsentBytes==holes && info.ZeroBytes==holes+info.ShortTailBytes &&
            info.ShortTailBytes==(bundle?timeline?212480:356864:0),
            "band coverage and zero-fill disclosure");
        Span<byte> edge=stackalloc byte[65];
        for(int point=0;point<=content.Length;point+=65536)
        {
            int start=Math.Max(0,point-23),length=Math.Min(edge.Length,content.Length-start);
            edge.Fill(0xAF);
            input.Read(start,edge[..length]);
            Require(edge[..length].SequenceEqual(content.AsSpan(start,length)) &&
                !edge[length..].ContainsAnyExcept((byte)0xAF),"unaligned boundary and destination isolation");
        }
        Parallel.For(0,800,new ParallelOptions{MaxDegreeOfParallelism=3},i=>
        {
            var random=new Random(unchecked(9863*i+31));
            int start=random.Next(0,content.Length+1);
            int length=Math.Min(content.Length-start,random.Next(1,135000));
            var b=new byte[length];
            Array.Fill(b,(byte)197);
            input.Read(start,b);
            Require(content.AsSpan(start,length).SequenceEqual(b),"random physical band or hole");
        });
        input.Read(input.Length,[]);
        Reject<InvalidDataException>(()=>input.Read(input.Length,new byte[1]),"sparse EOF");
        Reject<InvalidDataException>(()=>input.Read(-1,new byte[1]),"sparse negative");
        Reject<InvalidDataException>(()=>input.Read(long.MaxValue,new byte[8]),"sparse integer overflow");
        using var s=Session.Image(path);
        Require(s.SparseInfo==info && s.ImageFileBytes==info.StoredBytes && s.ImageInfo==null &&
            s.Layout.Count==(timeline?1:2),"sparse layout classification");
        using(var cts=new CancellationTokenSource())
        {
            Reject<OperationCanceledException>(()=>s.CheckImage(cts.Token,new OnLocalProgress(_=>cts.Cancel())),
                "cancel packed/logical check");
            Require(!s.Failed && s.ImageCheck==null,"cancel discards incomplete digest without poisoning source");
        }
        var check=s.CheckImage();
        string packed=!bundle?Digest(path).ToLowerInvariant():timeline?
            "f24a2c40550e710a537c230908706c60fd16af40eb7df45e4c6e41c41d0ea50a":
            "c764e71cae0551146f5c8c1032590c95db2aded8c22f7502fcb980b3d23c1a9e";
        Require(check.LogicalSha256==sha && check.Sparse==info &&
            check.StoredSha256==packed,"separate packed and logical hashes");
        if(timeline)
        {
            var view=s.Inspect(s.Layout.Single());
            var c=s.Read(view.Selection.Volumes.Single());
            Require(c.Stats.ReadableFiles==11 && !c.NeedsAttention,"APFS from sparse wrapper");
            using var original=new ImageSource(Path.Combine(root,"sample",plain));
            var catalog=Open(original);
            foreach(var e in c.Root.Descendants().Where(e=>e.Readable))
                Require(Contents(catalog,e.Path).AsSpan().SequenceEqual(Contents(c,e.Path)),"catalog and file bytes");
            var pair=s.CompareVersions(16);
            var table=s.CompareFile(pair,pair.Diff.Rows.Single(r=>r.Current?.Name=="行程表.csv"));
            var journal=s.CompareFile(pair,pair.Diff.Rows.Single(r=>r.Current?.Name=="海岸日记.txt"));
            Require(pair.ReferenceTree.Stats.ReadableFiles==5 && table.Same &&
                table.ReferenceSha256=="34f684cfb9d660dc0cbeb91db4869d484adbfdc3be88945f4ac6901b97869a58" &&
                table.CurrentSha256==table.ReferenceSha256,"unchanged bytes in a field-different sparse pair");
            Require(!journal.Same &&
                journal.ReferenceSha256=="04439de27bec7a9a070a76eee3814ccc22b748d50840dca06a573583a5bdc8aa" &&
                journal.CurrentSha256=="da1c6af1650118ffe4606fc3a6708d1107f7df3bf402cd1b5e9d3ee796a27577",
                "changed bytes in a sparse pair");
            if(mount)
            {
                char letter=TemporaryLetter();
                using(var drive=s.Attach(letter))
                {
                    foreach(var e in c.Root.Descendants().Where(e=>e.Readable))
                    {
                        var f=Path.Combine(letter+@":\",e.Path.TrimStart('\\'));
                        Require(File.ReadAllBytes(f).SequenceEqual(Contents(catalog,e.Path)),"actual Windows reads");
                    }
                    drive.Check();
                }
                Require(SpinWait.SpinUntil(()=>DriveLetters.Free(letter),5000),"letter released");
                var batch=VerifiedCopy.Run(s.Plan([c.Root]),Path.GetFullPath(Path.Combine(root,"sparse-cases")));
                Require(batch.Complete && batch.VerifiedFiles==11 &&
                    ArchiveAudit.Run(batch.Folder,batch.ManifestSha256).Complete,"verified export of sparse data");
            }
        }
        else
        {
            foreach(var volume in s.Layout)
            {
                var view=s.Inspect(volume);
                Require(s.Read(view.Selection.Volumes.Single()).Stats.ReadableFiles>0,"both GPT partitions readable");
            }
        }
        Console.WriteLine($"PASS  {info.Format} {name}: {supplied} bands, {holes:N0} absent bytes, {info.ShortTailBytes:N0} short tails, mounted {mount && timeline}");
    }
    static ISparseSource OpenSparseInput(string path,bool bundle)
    {
        if(bundle)return new SparseBundle(path);
        var raw=new ImageSource(path);
        try{return SparseFile.Detect(raw,default)??throw new InvalidDataException();}
        catch{raw.Dispose();throw;}
    }
    static void NegativeSparseFile(string folder,string scratch)
    {
        int serial=0;
        string New(byte[] data)
        {
            string file=Path.Combine(scratch,$"file-{++serial}.sparseimage");
            using var stream=new FileStream(file,FileMode.CreateNew);stream.Write(data);
            return file;
        }
        var good=File.ReadAllBytes(Path.Combine(folder,"Timeline.sparseimage"));
        void RejectBytes(byte[] bytes)
        {
            try{using var wrong=OpenSparseInput(New(bytes),false);}
            catch(Exception ex)when(ex is InvalidDataException or NotSupportedException){Require(true,"invalid sparse header");return;}
            throw new Exception($"Invalid sparse wrapper accepted at {serial}");
        }
        static void Put(byte[] b,int offset,uint value)=>BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(offset),value);
        foreach((int at,uint value) in new (int,uint)[]{(0,0),(4,2),(8,0),(12,0),(16,0),(24,1),(32,4),(60,9),(64,65),
            (68,11),(4092,37),(64,uint.MaxValue),(8,uint.MaxValue)})
        {
            var mutant=(byte[])good.Clone();Put(mutant,at,value);RejectBytes(mutant);
        }
        RejectBytes(good[..^1]);RejectBytes(good[..^512]);RejectBytes(good[..1024]);
        var large=new byte[4608];
        "sprs"u8.CopyTo(large);
        const uint last=3_500_000_000;
        Put(large,4,3);Put(large,8,1);Put(large,12,1);Put(large,16,last);Put(large,32,last);Put(large,64,last);
        large.AsSpan(4096).Fill(0x42);
        using(var input=OpenSparseInput(New(large),false))
        {
            byte[] slice=new byte[1024];input.Read(input.Length-1024,slice);
            Require(input.Length==last*512L && !slice.AsSpan(0,512).ContainsAnyExcept((byte)0) &&
                !slice.AsSpan(512).ContainsAnyExcept((byte)0x42),"unsigned logical band number beyond 2^31");
        }
        var changed=New(good);
        using(var s=Session.Image(changed))
        {
            var view=s.Inspect(s.Layout.Single());
            var cat=s.Read(view.Selection.Volumes.Single());
            File.SetLastWriteTimeUtc(changed,DateTime.UtcNow.AddHours(-1));
            Reject<IOException>(()=>cat.Verify(),"metadata changed after sparse inspection");
            Require(cat.Faulted && s.Failed,"stale sparse source retired");
        }
        Console.WriteLine("PASS  duplicate, invalid, truncated, unsupported, 1.79 TB logical boundary, stale-file handling");
    }
}

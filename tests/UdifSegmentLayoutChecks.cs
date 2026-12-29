using Apfs.Core;
using System.Security.Cryptography;
using System.Text.Json;
namespace Apfs.Tests;

internal static partial class Suite
{
    // Synthetic APFS fixture produced by tools/segment-sample.py. These paths
    // are fixed by the test, never selected from a manifest or from UDIF XML.
    internal static void UdifSegmentLayoutChecks(string root)
    {
        int before=count;
        string dir=Path.Combine(root,"segment-tests");
        string[] names=["Timeline.dmg","Timeline.002.dmgpart","Timeline.003.dmgpart","Timeline.004.dmgpart",
            "Timeline.005.dmgpart"];
        var paths=names.Select(name=>Path.Combine(dir,name)).ToArray();
        string single=Path.Combine(dir,"Timeline-single.dmg");
        byte[] plain=File.ReadAllBytes(Path.Combine(root,"sample","DemoTimeline.apfs"));
        byte[] manifest=File.ReadAllBytes(Path.Combine(dir,"manifest.json"));
        Require(Convert.ToHexStringLower(SHA256.HashData(manifest))==
            "ba3a1f1b5c63ab9819802a925e4a841620a6b5cb74601912baf60e989ef04aec","known split layout manifest");
        Require(plain.Length==4194304 && Convert.ToHexStringLower(SHA256.HashData(plain))==TimelineLogical,
            "known original Timeline APFS");
        using var doc=JsonDocument.Parse(manifest);
        var split=doc.RootElement.GetProperty("split");
        var rows=split.GetProperty("segments");
        for(int i=0;i<paths.Length;i++)
            Require(rows[i].GetProperty("name").GetString()==names[i] &&
                rows[i].GetProperty("storedSha256").GetString()==Digest(paths[i]).ToLowerInvariant(),"pinned member "+i);
        Require(doc.RootElement.GetProperty("single").GetProperty("storedSha256").GetString()==Digest(single).ToLowerInvariant(),
            "pinned single DMG");
        CheckSegmentReads(paths,plain);
        CheckSegmentOwnership(paths);
        var files=new List<ImageSource>();
        try
        {
            foreach(string path in paths)files.Add(new ImageSource(path));
            using var disk=UdifSource.OpenSegments(files,default);
            using var one=new ImageSource(single);
            using var reference=UdifSource.Open(one,default);
            Require(disk.Length==plain.Length && reference.Length==plain.Length,"both DMGs expose exactly the APFS bytes");
            var block=new byte[97271];
            for(int pos=0;pos<plain.Length;pos+=block.Length)
            {
                var window=block.AsSpan(0,Math.Min(block.Length,plain.Length-pos));
                window.Fill(0x5a);
                disk.Read(pos,window);
                Require(plain.AsSpan(pos,window.Length).SequenceEqual(window),"split vs APFS at "+pos);
                window.Fill(0xa5);
                reference.Read(pos,window);
                Require(plain.AsSpan(pos,window.Length).SequenceEqual(window),"single vs APFS at "+pos);
            }
            var result=ImageVerification.Run(disk,default,null);
            Require(result.LogicalSha256==TimelineLogical && result.StoredSha256==split.GetProperty("storedSha256").GetString() &&
                result is {StoredBytes:10841,TablesVerified:3,LogicalBytesWithCrc:499712,StoredCrcVerified:true},
                "split APFS stored, logical and skip coverage");
            CheckSegmentCatalogs(disk,plain);
            Require(files.All(f=>f.SameFile),"all five file stamps stable after catalog verification");
            using var stop=new CancellationTokenSource();
            Reject<OperationCanceledException>(()=>ImageVerification.Run(disk,stop.Token,
                new OnLocalProgress(p=>{if(p.Count==p.Total)stop.Cancel();})),"cancel as stored scan reaches 100 percent");
            Require(files.All(f=>f.SameFile),"cancel leaves ownership with the open disk");
        }
        finally{foreach(var file in files)file.Dispose();}
        foreach(string path in paths.Append(single))CheckReleased(path);
        Console.WriteLine($"PASS  {count-before:N0} segmented APFS layout checks, real handles and XIDs 20/16, SHA-256 {TimelineLogical}");
    }

    static void CheckReleased(string path)
    {
        // Request only read access. On Windows another reader would preclude
        // this exclusive open even if it permitted ordinary shared reads.
        using var handle=File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.None);
        Require(!handle.IsInvalid,"read-only exclusive reopen "+Path.GetFileName(path));
    }

    static void CheckSegmentOwnership(string[] paths)
    {
        var files=new List<ImageSource>();
        try
        {
            foreach(string path in paths)files.Add(new ImageSource(path));
            (files[0],files[4])=(files[4],files[0]);
            Reject<InvalidDataException>(()=>UdifSource.OpenSegments(files,default).Dispose(),"wrong order with live handles");
            Require(files.All(f=>f.SameFile),"caller still owns files after failed open");
            (files[0],files[4])=(files[4],files[0]);
            using(var disk=UdifSource.OpenSegments(files,default))
            {
                if(OperatingSystem.IsWindows())
                    foreach(string path in paths)
                        Reject<IOException>(()=>CheckReleased(path),"reader pins every segment until disposal");
                using var stop=new CancellationTokenSource();
                Reject<OperationCanceledException>(()=>ImageVerification.Run(disk,stop.Token,new StopReport(stop)),
                    "interrupted scan with open file handles");
            }
            foreach(string path in paths)CheckReleased(path); // Before any caller cleanup.
        }
        finally{foreach(var file in files)file.Dispose();}
    }

    sealed class SegmentReadTrace(ImageSource file,int number,Action<int,long,int> observe):ISource,IBufferedSource
    {
        public long Length=>file.Length;
        public void Read(long offset,Span<byte> destination)
        {
            observe(number,offset,destination.Length);
            file.Read(offset,destination);
        }
        public void BeginPass(bool checkLayout,CancellationToken cancel)=>((IBufferedSource)file).BeginPass(checkLayout,cancel);
        public void Dispose()=>file.Dispose();
    }

    static void CheckSegmentReads(string[] paths,byte[] plain)
    {
        var files=new List<ImageSource>();
        try
        {
            foreach(string path in paths)files.Add(new ImageSource(path));
            var reads=new List<(int Number,long Offset,int Length)>();
            bool fail=false;
            void Observe(int n,long p,int length)
            {
                if(p>=(n==5?571:1024))return;
                reads.Add((n,p,length));
                if(fail && n==5)throw new EndOfStreamException("injected final segment read error");
            }
            var traced=files.Select((file,i)=>new SegmentReadTrace(file,i+1,Observe)).ToArray();
            using(var disk=UdifSource.OpenSegments(traced,default))
            {
                Require(reads.Count==0,"indexing all parts reads no payload");
                var sample=new byte[63];
                disk.Read(555*512,sample);
                Require(reads.SequenceEqual([(1,394L,630),(2,0L,1024),(3,0L,1024),(4,0L,411)]) &&
                    sample.AsSpan().SequenceEqual(plain.AsSpan(555*512,sample.Length)),"read only the four zlib slices");
                reads.Clear();
                sample.AsSpan().Fill(0xa5);
                disk.Read(1088*512,sample);
                Require(reads.Count==0 && !sample.AsSpan().ContainsAnyExcept((byte)0),"SKIP at new table has no IO");
                disk.Read(1120*512-9,sample);
                Require(reads.SequenceEqual([(4,1001L,23),(5,0L,571)]) &&
                    sample.AsSpan().SequenceEqual(plain.AsSpan(1120*512-9,sample.Length)),"23+571 byte compressed tail");
                disk.BeginPass(true,default);
                fail=true;
                Reject<EndOfStreamException>(()=>disk.Read(1120*512,sample),"short final read cannot reuse cached output");
            }
            foreach(string path in paths)CheckReleased(path);
        }
        finally{foreach(var file in files)file.Dispose();}
    }

    static void CheckSegmentCatalogs(UdifSource disk,byte[] plain)
    {
        using var raw=new BufferSource(plain);
        var expected=new Container(raw);
        var actual=new Container(DiskLayout.Read(disk).Single().Open(disk));
        Require(expected.CheckpointIdentity==actual.CheckpointIdentity &&
            actual.Checkpoints.Select(c=>c.Xid).SequenceEqual([20UL,16UL]),"same APFS checkpoint descriptor ring");
        static Catalog Tree(Container container,ulong xid)
        {
            var selected=container.Inspect(container.Checkpoints.Single(c=>c.Xid==xid));
            return selected.Read(selected.Volumes.Single());
        }
        using var start=new Barrier(2);
        Task Worker(ulong xid,int files)=>Task.Factory.StartNew(()=>
        {
            start.SignalAndWait();
            var random=new Random((int)xid);
            int[] edges=[80,160,840,1040,1088,1120,1288,8192];
            for(int i=0;i<48;i++)
            {
                if(i%8==0)disk.BeginPass(true,default);
                int edge=512*edges[i%edges.Length];
                int at=Math.Max(0,edge-random.Next(1,40960));
                int length=Math.Min(plain.Length-at,edge-at+random.Next(1,49152));
                var sample=new byte[length+2];
                sample.AsSpan().Fill(0xc7);
                disk.Read(at,sample.AsSpan(1,length));
                Require(sample[0]==0xc7 && sample[^1]==0xc7 && sample.AsSpan(1,length).SequenceEqual(plain.AsSpan(at,length)),
                    "concurrent read spanning SKIP, zlib or EOF");
            }
            var original=Tree(expected,xid);
            var view=Tree(actual,xid);
            Require(view.Historical==(xid==16) && !view.Partial && view.Volume==original.Volume &&
                view.Stats.ReadableFiles==files,"same selected volume and file count "+xid);
            var entries=original.Root.Descendants().ToArray();
            int checkedAttributes=0;
            Require(entries.Select(e=>e.OriginalPath).SequenceEqual(view.Root.Descendants().Select(e=>e.OriginalPath)),
                "all names in checkpoint "+xid);
            foreach(var e in entries)
            {
                var copy=view.Find(e.Path)!;
                Require(e.ObjectId==copy.ObjectId && e.Kind==copy.Kind && e.Length==copy.Length && e.Readable==copy.Readable,
                    "file identity "+e.Path);
                if(e.Readable)
                    Require(Contents(original,e.Path).AsSpan().SequenceEqual(Contents(view,e.Path)),"payload "+e.Path);
                Require(e.Attributes.Count==copy.Attributes.Count,"attribute count "+e.Path);
                foreach(var attribute in e.Attributes)
                {
                    var related=copy.Attributes.Single(a=>a.Name==attribute.Name);
                    Require(related.Readable==attribute.Readable && related.Length==attribute.Length &&
                        (!attribute.Readable || original.ComputeHash(e,attribute:attribute)==view.ComputeHash(copy,attribute:related)),
                        "attribute bytes "+attribute.Name);
                    if(attribute.Readable)checkedAttributes++;
                }
            }
            view.Verify();
            Console.WriteLine($"PASS  segmented APFS XID {xid}, {entries.Length} entries, {files} files, {checkedAttributes} readable attributes");
        },CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
        Task.WaitAll(Worker(20,11),Worker(16,5));
        actual.VerifyStable();
    }
}

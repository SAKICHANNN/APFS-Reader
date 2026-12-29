using Apfs.Core;
using Apfs.Export;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExternalForkPolicyTests(string root)
    {
        var demo=File.ReadAllBytes(Path.Combine(root,"sample","DemoReader.apfs"));
        Require(demo.Length==4*MiB && Convert.ToHexString(SHA256.HashData(demo))==
            "2ECF87DFDF57ABF94BEB662F9E54ACFF5985B09744AA5594382FCFBC3E5B81FA","pinned demo for fork policy");
        byte[] packed=Convert.FromBase64String("eJxzDHAL1g3yV3TEQQMAjGAIZQ==");
        byte[] plain="APFS-RO!APFS-RO!APFS-RO!APFS-RO!"u8.ToArray();
        var header=ForkFixture.Header(4,plain.Length);
        var resource=ForkFixture.Legacy(packed);
        const int head=ForkFixture.HeaderBlock,body=ForkFixture.ForkBlock;
        const int headId=ForkFixture.HeaderId,bodyId=ForkFixture.ForkId;
        List<string> failures=[];
        void Case(string name,Action check)
        {
            try{check();Console.WriteLine("PASS  "+name);}
            catch(Exception ex)when(ex is not OutOfMemoryException){failures.Add(name+" "+ex.Message);}
        }

        // Keep the resource bytes identical. Only the compression claim
        // determines whether they belong to the body or an independent fork.
        foreach(var stream in new[]{0,bodyId})
        foreach(bool compressed in new[]{false,true})
            Case($"resource stream={stream} compressed={compressed}",()=>
            {
                using var src=new BufferSource(ForkFixture.Image(demo,compressed?plain.Length:0,
                    compressed?header:null,resource,marked:compressed,resourceId:stream));
                var view=new Container(src).OpenBest();
                var cat=view.Read(view.Volumes.Single());
                var file=cat.Find("sample")!;
                var plan=new CopyPlan(cat,[file],includeAttributes:true);
                var review=view.CheckSpace(cat);
                int streams=(compressed?1:0)+(stream==0?0:1);
                Require(review.Consistent && review.ComparedStreams==streams && src.DataReads==0,
                    "only external storage contributes mappings");
                Require(file.Readable && file.UsesCompression==compressed && plan is {Files:1,OptionalAttributes:1} &&
                    plan.ResourceForks==(compressed?0:1) && plan.ExtraCount==(compressed?1:2) &&
                    plan.Bytes==4+(compressed?plain.Length:resource.Length),"copy only independent attributes");
                if(compressed)
                    Require(file.Resource==null && Contents(cat,file.Path).AsSpan().SequenceEqual(plain),
                        "decode compressed resource into the one body");
                else
                {
                    Require(file.Resource is {Readable:true} && file.Length==0,"ordinary fork remains available");
                    var bytes=new byte[resource.Length];
                    cat.Read(file,0,bytes,file.Resource!);
                    Require(bytes.AsSpan().SequenceEqual(resource),"ordinary fork bytes");
                }
            });

        void Conflict(string name,byte[] image,bool aliasedNote=false)
        {
            Case(name,()=>
            {
                using var src=new BufferSource(image);
                var cat=Open(src);
                var file=cat.Find("sample")!;
                var plan=new CopyPlan(cat,[file],includeAttributes:true);
                Require(!file.Readable && file.Problem!=null && file.Resource==null &&
                    plan is {Files:0,Unavailable:1,ResourceForks:0},"conflicting compression storage rejected");
                if(aliasedNote)
                {
                    var note=file.Attributes.SingleOrDefault(a=>a.Name==ForkFixture.Note);
                    Require(note?.Readable!=true && plan.Bytes==0,
                        "no alternate access through the aliased attribute");
                    if(note!=null)Reject<IOException>(()=>cat.Read(file,0,new byte[1],note),"aliased attribute");
                }
                Reject<IOException>(()=>cat.Read(file,0,new byte[1]),"conflicting body");
                Require(src.DataReads==0 && !cat.Faulted,"reject by metadata before any payload read");
            });
        }
        Conflict("same stream and length",ForkFixture.Image(demo,plain.Length,header,header,resourceId:headId));
        Conflict("distinct streams on one block",ForkFixture.Image(demo,plain.Length,header,resource,forkBlock:head));
        foreach(var stream in new[]{headId,bodyId})
            Conflict($"extra claims compression stream {stream}",
                ForkFixture.Image(demo,plain.Length,header,resource,noteId:stream),true);
        Conflict("extra claims odd compression stream",
            ForkFixture.Image(demo,plain.Length,ForkFixture.Header(3,plain.Length,packed),null,noteId:headId),true);
        Conflict("extra claims fork with embedded header",
            ForkFixture.Image(demo,plain.Length,header,resource,external:false,noteId:bodyId),true);

        foreach(var move in new[]{0,head,body})
            Case($"relocate only block {move}",()=>
            {
                const int replacement=132;
                var old=ForkFixture.Image(demo,plain.Length,header,resource);
                var current=ForkFixture.Image(demo,plain.Length,header,resource,
                    headerBlock:move==head?replacement:head,forkBlock:move==body?replacement:body);
                if(move!=0)old.AsSpan(move*Bs,Bs).CopyTo(current.AsSpan(replacement*Bs));
                using var left=new BufferSource(old);
                using var right=new BufferSource(current);
                var a=Open(left);
                var b=Open(right);
                var row=VersionDiff.Run(a.Root,b.Root).Rows.Single();
                Require(row.Warnings==VersionWarnings.None && row.CanHash &&
                    row.Result==(move==0?VersionResult.SameFields:VersionResult.ChangedFields) &&
                    row.Fields==(move==0?VersionFields.None:VersionFields.MappedRanges),
                    "body layout comparison includes both streams");
                Require(left.DataReads==0 && right.DataReads==0,"metadata-only comparison");
                Require(Contents(a,"sample").AsSpan().SequenceEqual(plain) &&
                    Contents(b,"sample").AsSpan().SequenceEqual(plain),"relocation preserves plaintext");
            });

        // Cross one mapping with the other. Also make both checks reject both
        // mappings to distinguish per-stream counts from logical file counts.
        foreach(int[] free in new int[][]{[head],[body],[head,body]})
        foreach(bool indexFirst in new[]{false,true})
            Case($"bitmap blocks={string.Join(',',free)} index first={indexFirst}",()=>
            {
                long[] later=free.Select(block=>block==head?(long)body:head).Order().ToArray();
                var image=ForkFixture.Image(demo,plain.Length,header,resource);
                var bits=image.AsSpan(81*Bs,Bs);
                for(int i=0;i<free.Length;i++)
                {
                    int at=free[i],control=900+i;
                    Require(SpaceReader.Count(bits,at,at+1)==1 && SpaceReader.Count(bits,control,control+1)==0,
                        "one allocated block and one free control");
                    bits[at/8]^=(byte)(1<<(at%8));
                    bits[control/8]^=(byte)(1<<(control%8));
                }
                using var src=new BufferSource(image);
                var view=new Container(src).OpenBest();
                var cat=view.Read(view.Volumes.Single());
                var file=cat.Find("sample")!;
                Require(file.Readable && cat.Stats is {ReadableFiles:1,Unavailable:0} &&
                    cat.Stats.VisibleBytes==plain.Length,"one initial logical file");
                void Index()=>cat.Access.Protect(cat,new IndexCoverage(later,Bs,null),cat.Volume.Xid+1,default);
                bool Denied()
                {
                    if(file.Readable)return false;
                    Reject<IOException>(()=>cat.Read(file,0,new byte[1]),"denied by either restriction");
                    return file.Resource==null && cat.Partial && src.DataReads==0 && !cat.Faulted &&
                        cat.Stats is {ReadableFiles:0,Unavailable:1,VisibleBytes:0} &&
                        new CopyPlan(cat,[file]) is {Files:0,Unavailable:1,Bytes:0,ExtraCount:0};
                }
                if(indexFirst)Index();else view.CheckSpace(cat);
                bool first=Denied();
                if(indexFirst)view.CheckSpace(cat);else Index();
                Require(Denied() && first,"subtract one body exactly once without payload reads");
                Require(cat.IndexProtection is {BlockedFiles:1,BlockedAttributes:0} index &&
                    index.BlockedStreams==later.Length &&
                    cat.SpaceReview is {Complete:true,Consistent:false,ComparedStreams:2,
                        BlockedFiles:1,BlockedAttributes:0,CountMismatches:0} space &&
                    space.BlockedStreams==free.Length &&
                    space.ReportedFreeBytes==space.CountedFreeBytes,"retain both independent conflict reports");
            });
        Require(failures.Count==0,"external fork policy\n"+string.Join('\n',failures));
    }
}

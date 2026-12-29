using Apfs.Core;
using Apfs.Export;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExternalForkTests(string root,bool decode=false)
    {
        var demo=File.ReadAllBytes(Path.Combine(root,"sample","DemoReader.apfs"));
        Require(demo.Length==4*MiB && Convert.ToHexString(SHA256.HashData(demo))==
            "2ECF87DFDF57ABF94BEB662F9E54ACFF5985B09744AA5594382FCFBC3E5B81FA","pinned demo for external forks");
        // Independent Python zlib vector from the reader's decoder self-test.
        byte[] packed=Convert.FromBase64String("eJxzDHAL1g3yV3TEQQMAjGAIZQ==");
        byte[] plain="APFS-RO!APFS-RO!APFS-RO!APFS-RO!"u8.ToArray();
        byte[] odd=ForkFixture.Header(3,plain.Length,packed);
        byte[] even=ForkFixture.Header(4,plain.Length);
        byte[] fork=ForkFixture.Legacy(packed);
        byte[] other="Mac data"u8.ToArray();
        List<string> failures=[];
        void Check(string name,byte[]? header,byte[]? resource,byte[]? body,bool external=true,bool marked=true)
        {
            bool independent=header==null && !marked;
            using var src=new BufferSource(ForkFixture.Image(demo,independent?0:plain.Length,
                header,resource,external,marked));
            var cat=Open(src);
            var file=cat.Find("sample")!;
            var plan=new CopyPlan(cat,[file]);
            void Expect(bool test,string label)
            {
                if(!test)failures.Add(name+" "+label);
            }
            Expect(src.DataReads==0,"enumeration or plan read payload");
            Expect(file.Resource==null?!independent:independent && file.Resource.Readable,"fork classification");
            Expect(plan.ResourceForks==(independent?1:0) && plan.ExtraCount==plan.ResourceForks,
                "independent copy part");
            Expect(plan.Bytes==(body?.Length??0)+(independent?resource!.Length:0),"copy length");
            if(body==null)
            {
                Expect(!file.Readable && file.Problem!=null && plan is {Files:0,Unavailable:1},"body isolation");
                if(!file.Readable)Reject<IOException>(()=>cat.Read(file,0,new byte[1]),"unavailable body");
                Expect(src.DataReads==0,"isolated file read payload");
                return;
            }
            Expect(file.Readable && plan is {Files:1,Unavailable:0} && file.Length==body.Length,"ordinary file eligibility");
            if(!file.Readable)return;
            Expect(Contents(cat,file.Path).AsSpan().SequenceEqual(body),"body bytes");
            var note=file.Attributes.SingleOrDefault(a=>a.Name==ForkFixture.Note);
            Expect(note is {Readable:true,Length:4} && new CopyPlan(cat,[file],includeAttributes:true).OptionalAttributes==1,
                "ordinary additional attribute");
            if(note is {Readable:true})
            {
                byte[] data=new byte[4];
                cat.Read(file,0,data,note);
                Expect(data.AsSpan().SequenceEqual("note"u8),"ordinary additional attribute bytes");
            }
            if(independent && file.Resource is {Readable:true} attr)
            {
                byte[] data=new byte[resource!.Length];
                cat.Read(file,0,data,attr);
                Expect(data.AsSpan().SequenceEqual(resource),"ordinary resource bytes");
            }
            Expect(!cat.Faulted,"source still available");
        }
        Check("ordinary resource",null,other,[],marked:false);
        Check("odd embedded",odd,null,plain,external:false);
        Check("odd external",odd,null,plain);
        Check("odd embedded with fork",odd,other,plain,external:false);
        Check("odd external with fork",odd,other,plain);
        Check("fork-backed embedded",even,fork,plain,external:false);
        Check("missing header",null,other,null);
        Check("unsupported embedded",ForkFixture.Header(99,plain.Length),other,null,external:false);
        Check("external header without resource",even,null,null);
        if(decode)ExternalForkDecode(demo,failures);
        else
        {
            Check("external header with resource",even,fork,null);
            Check("external header without BSD flag",even,fork,null,marked:false);
        }
        Require(failures.Count==0,"compression storage isolation\n"+string.Join('\n',failures));
        Console.WriteLine("PASS  external header isolation, independent resources, attributes and odd compressed bodies");
    }

    static void ExternalForkDecode(byte[] demo,List<string> failures)
    {
        void Case(string name,Action verify)
        {
            try{verify();Console.WriteLine("PASS  "+name);}
            catch(Exception error)when(error is not OutOfMemoryException)
            {
                failures.Add(name+" "+error.Message);
            }
        }
        // Apple lzfse e634ca58 vectors also used in the reader self-test.
        // The expected plaintext is fixed independently of either decoder.
        foreach(var (codec,count,encoded) in new (int,int,string)[]
        {
            (8,1024,"6EFQRlMtUk8hOAjw//D/8P/wruNSTyEGAAAAAAAAAA=="),
            (12,8192,"YnZ4MgAgAAAMAEAAAAUAcKkle9v4EAAwkAAAADy8QA/vAHAFXAEAAFcAAAAA8Bu8IL8BwG8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAD8JAADwkwAAAAAA3wPA9wAA8JN8D/wk3wMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAALXoHwAAAAAAAAAAwIv9f/+P/w9idngk")
        })
        {
            byte[] expected=new byte[count];
            for(int i=0;i<count;i+=8)"APFS-RO!"u8.CopyTo(expected.AsSpan(i));
            var table=ForkFixture.OffsetTable(Convert.FromBase64String(encoded));
            CheckBytes(codec,expected,table);
        }
        byte[] large=new byte[72000];
        for(int i=0;i<large.Length;i++)large[i]=(byte)((i%251+i/65536)%251);
        byte[] fork=ForkFixture.Legacy(ForkFixture.Zlib(large.AsSpan(0,65536)),ForkFixture.Zlib(large.AsSpan(65536)));
        CheckBytes(4,large,fork);

        void CheckBytes(int codec,byte[] expected,byte[] resource)
        {
            foreach(bool external in new[]{false,true})
                Case($"codec {codec} bytes={expected.Length} external={external}",()=>
                {
                    var header=ForkFixture.Header(codec,expected.Length);
                    using var src=new BufferSource(ForkFixture.Image(demo,expected.Length,header,resource,external));
                    var cat=Open(src);
                    var file=cat.Find("sample")!;
                    var plan=new CopyPlan(cat,[file]);
                    Require(src.DataReads==0 && !cat.NeedsAttention && file.Readable && file.UsesCompression &&
                        file.Length==expected.Length,"metadata-only directory");
                    int start=expected.Length>65536?65531:expected.Length-32;
                    byte[] slice=new byte[32];
                    cat.Read(file,start,slice);
                    Require(slice.AsSpan().SequenceEqual(expected.AsSpan(start,slice.Length)),
                        "random first read and cross-block bytes");
                    string hash=Convert.ToHexStringLower(SHA256.HashData(expected));
                    Require(cat.ComputeHash(file)==hash && cat.ComputeHash(file)==hash &&
                        Contents(cat,file.Path).AsSpan().SequenceEqual(expected),"repeat plaintext and digest");
                    Require(file.Resource==null && plan is {Files:1,ResourceForks:0,ExtraCount:0} &&
                        plan.Bytes==expected.Length,"single body in copy plan");
                    Require(!cat.Faulted,"healthy source");
                });
        }

        byte[] shortFork=ForkFixture.Legacy(ForkFixture.Zlib(large.AsSpan(0,1024)));
        CheckBytes(4,large[..1024],shortFork);
        var valid=ForkFixture.Header(4,1024);
        foreach(string field in new[]{"magic","algorithm","size"})
            Case("wrong header "+field,()=>
            {
                var header=valid.ToArray();
                header[field=="magic"?0:field=="algorithm"?4:8]^=1;
                using var src=new BufferSource(ForkFixture.Image(demo,1024,header,shortFork));
                var cat=Open(src);
                var file=cat.Find("sample")!;
                Require(src.DataReads==0 && file.Readable,"deferred verification");
                byte[] dst=[0x5a];
                try{cat.Read(file,31,dst);throw new Exception("bad compressed header accepted");}
                catch(Exception e)when(e is InvalidDataException or NotSupportedException){}
                Require(dst[0]==0x5a && src.DataReads>0 && !cat.Faulted,"no bytes delivered for bad header");
                Require(file.Resource==null,"bad compressed header cannot release a raw resource");
            });

        foreach(int block in new[]{ForkFixture.HeaderBlock,ForkFixture.ForkBlock})
        foreach(string reason in new[]{"catalog","allocation","later index"})
            Case($"protect {block} {reason}",()=>
            {
                bool broken=reason=="catalog";
                var image=ForkFixture.Image(demo,1024,valid,shortFork,
                    headerBlock:broken && block==ForkFixture.HeaderBlock?28:ForkFixture.HeaderBlock,
                    forkBlock:broken && block==ForkFixture.ForkBlock?28:ForkFixture.ForkBlock);
                if(reason=="allocation")
                {
                    var bits=image.AsSpan(81*Bs,Bs);
                    Require(SpaceReader.Count(bits,block,block+1)==1 && SpaceReader.Count(bits,900,901)==0,
                        "allocated attribute and unallocated control");
                    bits[block/8]^=(byte)(1<<(block%8));
                    bits[900/8]^=(byte)(1<<(900%8));
                }
                using var src=new BufferSource(image);
                var view=new Container(src).OpenBest();
                var cat=view.Read(view.Volumes.Single());
                var file=cat.Find("sample")!;
                if(!broken)Require(file.Readable,"initially readable body");
                if(reason=="allocation")
                {
                    var review=view.CheckSpace(cat);
                    Require(review is {Complete:true,Consistent:false,BlockedFiles:1,BlockedAttributes:0,
                        CountMismatches:0} && review.ReportedFreeBytes==review.CountedFreeBytes,
                        "either allocation conflict belongs to the same body");
                }
                if(reason=="later index")
                {
                    cat.Access.Protect(cat,new IndexCoverage([block],Bs,null),cat.Volume.Xid+1,default);
                    Require(cat.IndexProtection is {BlockedFiles:1,BlockedAttributes:0},"either mapping protects body");
                }
                Require(!file.Readable && file.Resource==null && cat.Stats.Unavailable==1 &&
                    new CopyPlan(cat,[file]) is {Files:0,ResourceForks:0,Unavailable:1},"single denied body");
                Reject<IOException>(()=>cat.Read(file,0,new byte[1]),"body with restricted mapping");
                Require(src.DataReads==0 && !cat.Faulted,"no payload I/O through restricted mapping");
            });
    }
}

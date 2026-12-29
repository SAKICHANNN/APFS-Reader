using Apfs.Core;
using Apfs.Reader;
using Apfs.Reader.Transactions;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ContinuationPublishTests()
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() &&
            File.Exists(Path.Combine(root,"tests","Apfs.Tests.csproj")) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(root,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local continuation publication tests");
        using var art=new InputPath(Path.Combine(root,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        Console.WriteLine("CONTINUATION PUBLISH  "+folder.Folder);
        foreach(int mib in new[]{4,16})CycleCases.PublishContinuation(folder.Folder,mib);
        Console.WriteLine($"PASS  {count-before} native continuation publication checks");
    }

    static partial class CycleCases
    {
        internal static void PublishContinuation(string folder,int mib)
        {
            string PathFor(string name)=>Path.Combine(folder,$"publish-{mib}-{name}.apfs");
            static void Save(string path,byte[] bytes)
            {
                using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                stream.Write(bytes);
                stream.Flush(true);
            }
            string[] Partials()=>Directory.GetFiles(folder,".apfs-*.partial");
            var origin=VolumeOrigin.Fixture(4) with{MiB=mib};
            ulong t=origin.Created,stamp=t+10000,changed=t+20000;
            var data=new byte[65537];
            var body=new byte[65536+B+1];
            new Random(131).NextBytes(data);
            new Random(213).NextBytes(body);
            var file=new VolumeRevision(16,74,"original.raw",data,t,t+100,t+200,t+300);
            var keep=file with{Id=23,Parent=2,Name="keep",Data=[1,2,3]};
            var dir=file with{Id=74,Parent=2,Name="照片",Data=null};
            var trim=keep with{Id=90,Name="trim"};
            VolumeRevision[] rows=[file,keep,dir,trim];
            VolumeRevision[] revised=[file with{Data=body,Modified=changed,Changed=changed},keep,dir,
                trim with{Data=[],Modified=changed,Changed=changed}];
            var initial=VolumeTransaction.StartVolume(origin,rows,stamp);
            var image=initial.Snapshot(PublicationStage.Clean);
            var expected=new ReopenReceipt(image.Length,origin.Container,origin.Volume,origin.Label,2,Hash(image));
            byte[] successor=initial.Next(revised,changed).Snapshot(PublicationStage.Clean);
            ContinuationEdit[] Edits()=>[new(trim.Id,[]),new(file.Id,body.ToArray())];
            string source=PathFor("source"),target=PathFor("result");
            Save(source,image);
            if(mib==4)
            {
                string rejected=PathFor("rejected"),marker=PathFor("existing");
                byte[] sentinel=[6,1,4,9];
                Save(marker,sentinel);
                void Attempt(string input,ReopenReceipt proof,string output,CancellationToken cancel=default)=>
                    ReopenSource.PublishContinuation(input,proof,output,Edits(),changed,cancel);
                Reject<OperationCanceledException>(()=>Attempt(source,expected,rejected,new(true)),"pre-canceled");
                Reject<IOException>(()=>Attempt(source,expected,source.ToUpperInvariant()),"source alias");
                Reject<IOException>(()=>Attempt(source,expected,rejected+"work"),"workspace is not a destination");
                Reject<IOException>(()=>Attempt(source,expected,Path.GetFileName(rejected)),"relative destination");
                Reject<IOException>(()=>Attempt(source,expected,marker),"existing file");
                Require(File.ReadAllBytes(marker).AsSpan().SequenceEqual(sentinel),"existing target preserved");
                Reject<InvalidDataException>(()=>Attempt(source,expected with{Xid=3},rejected),"wrong checkpoint count");
                Reject<InvalidDataException>(()=>Attempt(source,expected with{Bytes=256L<<20},rejected),"chunked profile");
                Reject<InvalidDataException>(()=>Attempt(source,expected with{VolumeId=Guid.NewGuid()},rejected),
                    "valid digest, wrong volume");
                Reject<InvalidDataException>(()=>Attempt(source,expected with{ContainerId=Guid.NewGuid()},rejected),
                    "valid digest, wrong container");
                Reject<InvalidDataException>(()=>Attempt(source,expected with{Label=expected.Label+"2"},rejected),
                    "valid digest, wrong label");
                Reject<InvalidDataException>(()=>ReopenSource.PublishContinuation(source,expected,rejected,
                    [new(file.Id,body),new(dir.Id,[])],changed),"invalid change set creates no stage");

                var altered=image.ToArray();
                int at=altered.AsSpan().IndexOf(data);
                Require(at>=0,"find original regular-file payload");
                altered[at+1234]^=1;
                string stale=PathFor("stale");
                Save(stale,altered);
                Reject<InvalidDataException>(()=>Attempt(stale,expected,rejected),"changed regular-file payload");
                var opaque=image.ToArray();
                opaque[^1]^=1;
                string hidden=PathFor("opaque");
                Save(hidden,opaque);
                Reject<InvalidDataException>(()=>Attempt(hidden,expected with{Sha256=Hash(opaque)},rejected),
                    "externally pinned but noncanonical predecessor");
                Require(!File.Exists(rejected) && Partials().Length==0,"rejection before any staging");

                // Even a matching digest of the actual file cannot substitute
                // for the exact expected bytes of the generated predecessor.
                using(var bytes=new BufferSource(opaque))
                    Reject<InvalidDataException>(()=>ActiveImage.CheckRevision(bytes,origin,2,Hash(opaque),default,image),
                        "byte comparator rejects differing padding");

                void Interrupted(string name,Func<ScanProgress,bool> when,byte[] contents,bool collide=false)
                {
                    using var stop=new CancellationTokenSource();
                    string destination=PathFor(name);
                    var before=Partials();
                    bool reached=false;
                    var callback=new OnLocalProgress(p=>
                    {
                        if(!when(p))return;
                        reached=true;
                        if(collide)Save(destination,sentinel);
                        else stop.Cancel();
                    });
                    Exception? failure=null;
                    try{ReopenSource.PublishContinuation(source,expected,destination,Edits(),changed,stop.Token,callback);}
                    catch(OperationCanceledException e) when(!collide && e.CancellationToken==stop.Token){failure=e;}
                    catch(IOException e) when(collide){failure=e;}
                    Require(reached && failure!=null,"no successful receipt on "+name);
                    string partial=Partials().Except(before).Single();
                    Require(failure!.Message.Contains(partial,StringComparison.OrdinalIgnoreCase) &&
                        File.ReadAllBytes(partial).AsSpan().SequenceEqual(contents),"retained exact stage on "+name);
                    Require(collide?File.ReadAllBytes(destination).AsSpan().SequenceEqual(sentinel):
                        !File.Exists(destination),"no overwrite or publication on "+name);
                    Require(File.ReadAllBytes(source).AsSpan().SequenceEqual(image),"unchanged predecessor on "+name);
                }
                Interrupted("copy-canceled",p=>p.Total==image.Length && p.Count==(1<<20),image[..(1<<20)]);
                Interrupted("before-revision",p=>p.Total==2 && p.Count==0,image);
                Interrupted("after-revision",p=>p.Total==2 && p.Count==1,successor);
                Interrupted("late-collision",p=>p.Total==2 && p.Count==1,successor,true);
            }

            var edits=Edits();
            var earlier=Partials();
            bool first=false,last=false;
            var progress=new OnLocalProgress(p=>
            {
                if(!first)
                {
                    first=true;
                    Array.Clear(edits[1].Data);
                    edits[0]=new(dir.Id,[]);
                }
                if(p.Total==2 && p.Count==1)
                {
                    last=true;
                    Reject<IOException>(()=>File.OpenHandle(source,FileMode.Open,FileAccess.Read,FileShare.None).Dispose(),
                        "source pinned through final verification");
                    // A sharing mode that permits only readers also excludes
                    // a write or delete lease held by the publisher.
                    using var reader=File.OpenHandle(source,FileMode.Open,FileAccess.Read,FileShare.Read);
                    Require(RandomAccess.GetLength(reader)==image.Length,"source lease is read-only");
                    string partial=Partials().Except(earlier).Single();
                    Reject<IOException>(()=>File.OpenHandle(partial,FileMode.Open,FileAccess.Read,
                        FileShare.ReadWrite|FileShare.Delete).Dispose(),"stage remains exclusive");
                    Require(!File.Exists(target),"final name hidden during verification");
                }
            });
            var proof=expected with{Sha256=expected.Sha256.ToLowerInvariant()};
            var receipt=ReopenSource.PublishContinuation(source,proof,target,edits,changed,progress:progress);
            Reject<IOException>(()=>ReopenSource.PublishContinuation(source,expected,target,
                [new(file.Id,[1])],changed),"existing complete publication");
            var output=File.ReadAllBytes(target);
            Require(first && last && Partials().ToHashSet().SetEquals(earlier),"completed only this stage");
            Require(receipt==expected with{Xid=3,Sha256=Hash(output)} && output.AsSpan().SequenceEqual(successor),
                "exact on-disk successor, pinned identity and immutable plan");
            Require(File.ReadAllBytes(source).AsSpan().SequenceEqual(image),"unchanged on success");
            Observe(output,[[],rows,revised],3);
            using var reopened=ReopenSource.Open(target,receipt);
            reopened.Verify();
            Require(Contents(reopened.Catalog,"trim").Length==0 &&
                Contents(reopened.Catalog,"keep").AsSpan().SequenceEqual(keep.Data) &&
                Contents(reopened.Catalog,"照片/original.raw").AsSpan().SequenceEqual(body),"independent reopen");
            Console.WriteLine($"Published {mib} MiB  {expected.Sha256} -> {receipt.Sha256}");
        }
    }
}

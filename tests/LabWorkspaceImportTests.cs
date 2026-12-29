using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    static WorkspaceReceipt ImportFixture(Catalog blank,string binding,WorkspaceLog log,
        WorkspaceFileGuard guard,int budget,ChunkItem[] items,CancellationToken cancel=default)=>
        ReopenImportFixture.ImportVerified(blank,binding,log,guard,budget,items,static ()=>{},static ()=>{},cancel);

    public static void LabWorkspaceImportTests(string output)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((output=="artifacts" || output==artifacts) && DriverLabLocation.Allowed(project) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"local import tests only");
        using var art=new InputPath(artifacts);
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName);
        string folder=CycleCases.CreateWorkspaceDirectory();
        using var pin=new InputPath(folder);
        Console.WriteLine("IMPORT  "+folder);
        string NewPath()=>Path.Combine(folder,Guid.NewGuid().ToString("N")+".apfswork");
        using var image=Fresh(4,[],(_,_,_)=>throw new Exception("blank source read"));
        var blank=InspectFresh(image);
        var header=new byte[4096];
        image.Read(0,header);
        string binding=Convert.ToHexString(SHA256.HashData(header)); // Independent synthetic source binding.
        const ulong T=FreshTime;
        const int page=WorkspaceData.Page;
        int budget=VolumeTransaction.PayloadPages(4);
        var bytes=new byte[page*2+4037];
        new Random(7782).NextBytes(bytes);
        var reads=new List<(long At,int Size)>();
        int Read(long at,Span<byte> part)
        {
            reads.Add((at,part.Length));
            bytes.AsSpan(checked((int)at),part.Length).CopyTo(part);
            return part.Length;
        }
        var file=new ChunkItem(16,79,"原稿.bin",bytes.Length,Read,T,T+100,T+200,T+300);
        var dir=new ChunkItem(79,2,"目录",0,null,T+400,T+500,T+600,T+700);
        var zero=file with{Id=21,Parent=2,Name="empty",Length=0,Read=(_,_)=>throw new Exception("empty file read")};
        ChunkItem[] rows=[file,dir,zero];
        string path=NewPath();
        WorkspaceReceipt result;
        using(var guard=WorkspaceFileGuard.Open(path,true))
        using(var log=new WorkspaceLog(guard.Stream,binding,true))
        {
            WorkspaceReceipt Import(ChunkItem[] items,int? quota=null)=>
                ImportFixture(blank,binding,log,guard,quota??budget,items);
            var initial=WorkspaceReceipt.Capture(log,guard.Stream,binding);
            using(var other=WorkspaceFileGuard.Open(NewPath(),true))
                Reject<InvalidDataException>(()=>ImportFixture(blank,binding,log,other,budget,rows),"foreign handle");
            Reject<InvalidDataException>(()=>ImportFixture(blank,new string('1',64),log,guard,budget,rows),
                "foreign identity");
            using(var foreign=Fresh(4,[NewItem(16,2,"present")],(_,_,_)=>throw new Exception()))
                Reject<InvalidDataException>(()=>ImportFixture(InspectFresh(foreign),binding,log,guard,budget,rows),
                    "nonblank catalog");
            Reject<InvalidDataException>(()=>Import(rows,budget+1),"inflated volume budget");
            Reject<WorkspaceRefused>(()=>Import(rows,35),"one page below the required volume budget");
            Reject<WorkspaceRefused>(()=>Import([file,dir with{Parent=79}]),"cycle");
            Reject<WorkspaceRefused>(()=>Import([file,dir with{Name="e\u0301"}]),"not NFC");
            Reject<WorkspaceRefused>(()=>Import([file,dir with{Name="$RECYCLE.BIN"}]),"reserved root folder");
            Reject<InvalidDataException>(()=>Import([dir,file,zero,zero with{Id=22,Name="EMPTY"}]),"ambiguous siblings");
            Reject<InvalidDataException>(()=>Import([file,dir,zero with{Id=16}]),"duplicate ID");
            Reject<InvalidDataException>(()=>Import([file]),"missing parent");
            Reject<InvalidDataException>(()=>Import([file,dir with{Length=1}]),"payload on directory");
            Reject<InvalidDataException>(()=>Import([file,dir with{Accessed=T+1}]),"lost nanoseconds");
            Reject<InvalidDataException>(()=>Import([dir,file with{Length=(4L<<30)+1}]),"per-file block cap");
            Reject<InvalidDataException>(()=>Import(Enumerable.Range(0,5).Select(i=>file with
                {Id=(ulong)(16+i),Name="big"+i,Length=4L<<30,Parent=2}).ToArray()),"manifest size cap");
            Require(reads.Count==0 && WorkspaceReceipt.Capture(log,guard.Stream,binding)==initial,
                "preflight rejected before providers or disk changes");
            result=Import(rows,36);
            (long,int)[] pass=[(0,page),(page,page),(2*page,4037)];
            Require(reads.SequenceEqual(pass.Concat(pass)),"bounded sequential reads and independent verification pass");
            Require(result.Generation==1 && result.Bytes==(17+17+2+3)*4096 && result.Sha256==log.Fingerprint,
                "exact log length including 4037-byte tail and single seal");
            Reject<InvalidDataException>(()=>Import(rows),"already committed");
            Require(WorkspaceReceipt.Capture(log,guard.Stream,binding)==result,"existing revision untouched");
        }
        using(var guard=WorkspaceFileGuard.Open(path,false))
        using(var log=new WorkspaceLog(guard.Stream,binding,false))
        {
            Require(result==WorkspaceReceipt.Capture(log,guard.Stream,binding),"stable offline receipt");
            var tree=new WorkspaceTree(blank,log,guard.AvailableBytes);
            tree.Bind(new BlankVolumeAdmission(budget));
            var node=tree.Find(@"\目录\原稿.bin")!;
            ulong stamp=(ulong)DateTime.UnixEpoch.ToFileTimeUtc()+T/100;
            Require(tree.Root.Children!.Count==2 && node.Key==WorkspaceTree.FirstNew && node.Parent!.Key==node.Key+2 &&
                node.Info.Creation==stamp && node.Info.Write==stamp+1 && node.Info.Change==stamp+2 && node.Info.Access==stamp+3 &&
                node.Parent.Info.Access==stamp+7 && tree.Find(@"\empty") is {Folder:false,Length:0},
                "sparse IDs, later parent, metadata and empty file");
            byte[] copy=new byte[bytes.Length];
            Require(tree.Read(node,0,copy)==copy.Length && bytes.SequenceEqual(copy),"exact reopened content");
            tree.Write(node,page-1,"changed"u8);
            Require(log.Generation==2 && tree.Read(node,page-1,copy.AsSpan(0,7))==7 &&
                copy.AsSpan(0,7).SequenceEqual("changed"u8),"normal edits after independent reopen");
        }
        using(var guard=WorkspaceFileGuard.Open(NewPath(),true))
        using(var log=new WorkspaceLog(guard.Stream,binding,true))
            Require(ImportFixture(blank,binding,log,guard,budget,[zero,dir,file])==result,
                "input order does not change workspace identity");
        using(var guard=WorkspaceFileGuard.Open(NewPath(),true))
        using(var log=new WorkspaceLog(guard.Stream,binding,true))
        {
            var many=Enumerable.Range(0,60).Select(i=>zero with{Id=(ulong)(i+16),Name="zero"+i}).ToArray();
            var receipt=ImportFixture(blank,binding,log,guard,budget,many);
            Require(receipt.Bytes==4*4096 && log.Generation==1,"multi-page manifest without body pages");
        }
        foreach(bool beforeSeal in new[]{true,false})
        {
            using var guard=WorkspaceFileGuard.Open(NewPath(),true);
            using var log=new WorkspaceLog(guard.Stream,binding,true);
            void Fail()=>throw new IOException("injected binding check failure");
            Reject<IOException>(()=>ReopenImportFixture.ImportVerified(blank,binding,log,guard,budget,rows,
                beforeSeal?Fail:static ()=>{},beforeSeal?static ()=>{}:Fail),"verification failure cannot return a receipt");
            Require(log.Faulted && log.Generation==(beforeSeal?0:1),"unsealed or sealed fault is terminal");
        }
        foreach(string failure in new[]{"short","changed","cancel","throw"})
        {
            string failed=NewPath();
            using var stop=new CancellationTokenSource();
            int calls=0;
            int Fail(long at,Span<byte> part)
            {
                calls++;
                if(calls==2 && failure=="throw")throw new IOException("synthetic read error");
                int n=Read(at,part);
                if(calls==2 && failure=="short")return n-1;
                if(calls==2 && failure=="cancel")stop.Cancel();
                if(calls==4 && failure=="changed")part[^1]^=1;
                return n;
            }
            using(var guard=WorkspaceFileGuard.Open(failed,true))
            using(var log=new WorkspaceLog(guard.Stream,binding,true))
            {
                void Attempt()=>ImportFixture(blank,binding,log,guard,budget,[dir,file with{Read=Fail}],stop.Token);
                if(failure=="cancel")Reject<OperationCanceledException>(Attempt,failure);
                else if(failure=="throw")Reject<IOException>(Attempt,failure);
                else Reject<InvalidDataException>(Attempt,failure);
                Require(log.Faulted && log.Generation==0 && log.FileBytes>4096,"terminal unsealed log "+failure);
            }
            using(var guard=WorkspaceFileGuard.Open(failed,false))
            using(var log=new WorkspaceLog(guard.Stream,binding,false))
            {
                long length=guard.Stream.Length;
                Require(log.Generation==0 && log.Metadata==null && log.RecoveredTailBytes==length-4096,"unsealed evidence "+failure);
                Reject<InvalidDataException>(()=>ImportFixture(blank,binding,log,guard,budget,rows),
                    "do not append to a recovered tail");
                Require(!log.Faulted && guard.Stream.Length==length,"preserved failed log "+failure);
            }
        }
        long used=Directory.EnumerateFiles(folder).Sum(p=>new FileInfo(p).Length);
        Require(used<2L<<20,"small synthetic logs");
        Console.WriteLine($"PASS  {count-before} workspace import checks, logs={used}, sha256={result.Sha256}");
    }
}

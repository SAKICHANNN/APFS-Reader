using Apfs.Core;
using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ContinuationHistoryTests()
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        Require(OperatingSystem.IsWindows() &&
            File.Exists(Path.Combine(root,"tests","Apfs.Tests.csproj")) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(root,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local history tests");
        using var art=new InputPath(Path.Combine(root,"artifacts"));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        using var folder=new InputPath(CycleCases.CreateWorkspaceDirectory());
        Console.WriteLine("CONTINUATION HISTORY  "+folder.Folder);
        CycleCases.ContinuationHistory(folder.Folder);
        Console.WriteLine($"PASS  {count-before} native history replay checks");
    }

    static partial class CycleCases
    {
        internal static void ContinuationHistory(string folder)
        {
            string PathFor(string name)=>Path.Combine(folder,"history-"+name+".apfs");
            string Save(string name,byte[] bytes)
            {
                string path=PathFor(name);
                using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
                stream.Write(bytes);
                stream.Flush(true);
                return path;
            }
            var origin=VolumeOrigin.Fixture(4);
            ulong t=origin.Created;
            var data=new byte[2*B+29];
            new Random(575).NextBytes(data);
            var item=new VolumeRevision(16,45,"note.raw",data,t,t+100,t+200,t+300);
            var dir=item with{Id=45,Parent=2,Name="照片",Data=null};
            var gone=item with{Id=199,Name="deleted",Data=[1,4,2],Accessed=t+17};
            var keep=Enumerable.Range(0,25).Select(i=>item with{Id=(ulong)(50+i),Name=$"keep{i}",Data=[]}).ToArray();
            // The highest file ID disappears before the first reopen. No
            // visible inode, even in the last three checkpoints, implies 200.
            var history=new VolumeRevision[8][];
            history[0]=[];
            history[1]=[item,dir,gone,..keep];
            history[2]=[item,dir,..keep];
            var first=VolumeTransaction.StartVolume(origin,history[1],t+10000);
            var current=first.Next(history[2],t+20017);
            byte[] image=current.Snapshot(PublicationStage.Clean);
            var receipt=new ReopenReceipt(image.Length,origin.Container,origin.Volume,origin.Label,3,Hash(image));
            string path=Save("3",image);
            using var firstSource=new BufferSource(image);
            var initial=new Container(firstSource);
            int oldHeader=checked((int)initial.Inspect(initial.Checkpoints[1]).Volumes.Single().Block);
            int payload=image.AsSpan().IndexOf(data);
            Require(payload>0 && payload%B==0,"original XID 2 payload");
            for(int xid=3;xid<=7;xid++)
            {
                using(var opened=ReopenSource.Open(path,receipt))
                {
                    var plan=opened.PrepareContinuation();
                    Require(plan.Origin==origin && plan.NextObjectId==200 && plan.Sha256==Hash(image) &&
                        plan.Modified==current.Modified,"exact predecessor including retirement and nanoseconds");
                    Reject<InvalidDataException>(()=>plan.Replace(gone.Id,[8],t+90000),"retired ID stays unavailable");
                }
                // XID 5 has the same tree and publication time as XID 4.
                // It still has a distinct native transaction and allocation.
                ulong modified=xid==4?current.Modified:t+(ulong)(xid+1)*10000;
                byte[] body=xid switch
                {
                    4=>item.Data!.ToArray(),
                    5=>[],
                    6=>new byte[65537],
                    _=>[(byte)xid,0x35,0x57]
                };
                item=item with{Data=body,Modified=modified,Changed=modified};
                history[xid]=[item,dir,..keep];
                current=current.Next(history[xid],modified);
                var expected=ReplayPlan(current,image);
                string output=PathFor((xid+1).ToString());
                var result=ReopenSource.PublishContinuation(path,receipt,output,[new(item.Id,body)],modified);
                Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(image),"predecessor unchanged after reopen");
                image=File.ReadAllBytes(output);
                Require(result==receipt with{Xid=xid+1,Sha256=Hash(image)} &&
                    image.AsSpan().SequenceEqual(expected),"native continuation matches uninterrupted writer");
                Observe(image,history,xid+1);
                path=output;
                receipt=result;
                Console.WriteLine($"Reopened XID {xid} -> {xid+1}  {receipt.Sha256}");
                if(xid==6)
                {
                    // The retired XID 2 main slot is now absent from every
                    // visible and deferred set. A matching whole-file digest
                    // alone cannot authorize noncanonical historical bytes.
                    void RejectHistory(string name,byte[] altered)
                    {
                        string candidate=Save(name,altered);
                        Reject<InvalidDataException>(()=>ReopenSource.Open(candidate,receipt).Dispose(),
                            "independent receipt detects altered source");
                        using var opened=ReopenSource.Open(candidate,receipt with{Sha256=Hash(altered)});
                        Reject<InvalidDataException>(()=>opened.PrepareContinuation(),name);
                        Require(File.ReadAllBytes(candidate).AsSpan().SequenceEqual(altered),"rejection preserves input");
                    }
                    var padding=image.ToArray();
                    padding[payload+data.Length]^=1;
                    RejectHistory("retired-padding",padding);
                    var changed=image.ToArray();
                    var header=changed.AsSpan(oldHeader*B,B);
                    WriteUInt64LittleEndian(header[176..],201);
                    FixtureChecksum(header);
                    RejectHistory("retired-high-water",changed);
                    var outside=image.ToArray();
                    var map=outside.AsSpan((oldHeader-1)*B,B);
                    WriteUInt64LittleEndian(map[48..],1);
                    FixtureChecksum(map);
                    RejectHistory("retired-foreign-pointer",outside);
                }
            }
            using var last=ReopenSource.Open(path,receipt);
            last.Verify();
            Require(receipt.Xid==8 && Contents(last.Catalog,"照片/note.raw").AsSpan().SequenceEqual(item.Data),
                "XID 8 readable after first main-slot reuse");
            Reject<InvalidDataException>(()=>last.PrepareContinuation(),"cannot replay overwritten XID 2");
            Reject<InvalidDataException>(()=>ReopenSource.PublishContinuation(path,receipt,PathFor("9"),
                [new(item.Id,[1])],t+90000),"no publication after the first wrap");
            Require(!File.Exists(PathFor("9")) && Directory.GetFiles(folder,"*.partial").Length==0,
                "unsupported history creates no output or stage");
        }
    }
}

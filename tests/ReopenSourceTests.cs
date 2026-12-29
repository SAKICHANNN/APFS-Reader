using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ReopenSourceTests(string output)
    {
        int before=count;
        string project=Environment.CurrentDirectory;
        Require(output=="artifacts" && DriverLabLocation.Allowed(project) &&
            typeof(Suite).Assembly.Location.StartsWith(Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase),"checkout-local reopen tests");
        using var art=new InputPath(Path.Combine(project,output));
        using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
        string folder=CycleCases.CreateWorkspaceDirectory();
        using var pin=new InputPath(folder);
        Console.WriteLine("REOPEN  "+folder);
        string Save(string name,byte[] bytes)
        {
            string path=Path.Combine(folder,name+".apfs");
            using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(bytes);
            return path;
        }
        static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        const ulong T=FreshTime;
        var origin=LabCycleOrigin.Fixture(4);
        var data=new byte[65537];
        new Random(321).NextBytes(data);
        var file=new LabCycleRevision(16,2,"old",[2],T,T+100,T+200,T+300);
        var folderRow=new LabCycleRevision(74,2,"照片",null,T+400,T+500,T+600,T+700);
        var initial=LabCycle.StartVolume(origin,[file,folderRow]);
        var moved=file with{Parent=74,Name="a.raw",Data=data};
        var empty=file with{Id=90,Name="empty",Data=[]};
        var plan=initial.Next([moved,empty,folderRow]);
        var image=plan.Snapshot(LabCycleStage.Clean);
        string path=Save("published",image);
        var proof=new ReopenReceipt(image.Length,origin.Container,origin.Volume,origin.Label,3,plan.FinalSha256);
        Require(proof.Sha256==Hash(image),"known publication digest");
        var resume=NativeVolumes.InspectPrevious(path,proof.Sha256.ToLowerInvariant());
        Require(resume.Previous==new NativePrevious(path,proof) && resume.DataBytes==data.Length &&
            resume.Files==2 && resume.Folders==1 && resume.Xid==3 && resume.MiB==4 &&
            resume.Label==proof.Label && resume.Image==path && resume.Sha256==proof.Sha256,
            "preview from a separately held whole-image digest");
        Reject<ArgumentException>(()=>NativeVolumes.InspectPrevious(path,""),"missing publication receipt");
        Reject<OperationCanceledException>(()=>NativeVolumes.InspectPrevious(path,proof.Sha256,new(true)),
            "preview cancelled before opening");
        Reject<InvalidDataException>(()=>NativeVolumes.InspectPrevious(path,new string('F',64)),"wrong publication");
        Reject<ArgumentException>(()=>NativeVolumes.PreviewResume(resume,path),"keep the selected source intact");
        string destination=Path.Combine(folder,"next.apfs");
        NativeVolumes.PreviewResume(resume,destination);
        Require(!File.Exists(destination) && !File.Exists(NativeVolumes.BasePath(destination)) &&
            !File.Exists(NativeVolumes.WorkspacePath(destination)),"preview is read-only");
        Require(Hash(File.ReadAllBytes(path))==proof.Sha256,"source is unchanged by preview and refusals");
        void Refuse(ReopenReceipt receipt)=>Reject<InvalidDataException>(()=>ReopenSource.Open(path,receipt),"invalid evidence");
        Reject<ArgumentNullException>(()=>ReopenSource.Open(path,null!),"no evidence");
        Refuse(proof with{Bytes=8L<<20});
        Refuse(proof with{Bytes=16L<<20});
        Refuse(proof with{ContainerId=Guid.NewGuid()});
        Refuse(proof with{VolumeId=Guid.NewGuid()});
        Refuse(proof with{Xid=2});
        Refuse(proof with{Xid=1});
        Refuse(proof with{Label="other"});
        Refuse(proof with{Sha256=""});
        Refuse(proof with{Sha256=new string('0',64)});
        Reject<IOException>(()=>ReopenSource.Open(path+":stream",proof),"alternate stream");
        Reject<IOException>(()=>ReopenSource.Open("relative.apfs",proof),"relative path");
        Reject<OperationCanceledException>(()=>ReopenSource.Open(path,proof,new(true)),"cancelled");
        ChunkItem[] rows;
        using(var opened=ReopenSource.Open(path,proof))
        {
            rows=ReopenEntries.Extract(opened.Selection,opened.Catalog);
            Require(rows.Length==3 && rows[0] is {Id:16,Parent:74,Name:"a.raw"} && rows[1].Read==null &&
                rows[2] is {Id:90,Length:0,Read:not null},"sparse IDs and latest tree");
            Reject<IOException>(()=>File.OpenHandle(path,FileMode.Open,FileAccess.Read,FileShare.None).Dispose(),
                "source handle remains pinned");
            Import(opened,4,@"\照片\a.raw");
            opened.Verify();
        }
        Reject<InvalidDataException>(()=>rows[0].Read!(0,new byte[4]),"closed lease cannot supply bytes");
        Require(Hash(File.ReadAllBytes(path))==proof.Sha256,"published source unchanged");
        using(var reopened=ReopenSource.Open(path,proof))
        {
            Reject<OperationCanceledException>(()=>reopened.Verify(new(true)),"cancel after acquisition");
            Reject<ObjectDisposedException>(()=>reopened.Verify(),"failed verification invalidates lease");
        }
        void BadImage(string name,byte[] bytes,int xid=3)
        {
            string other=Save(name,bytes);
            // Deliberately supply this fixture's own digest to isolate the
            // format and checkpoint checks from the initial SHA-256 gate.
            Reject<InvalidDataException>(()=>ReopenSource.Open(other,proof with{Xid=xid,Sha256=Hash(bytes)}),name);
        }
        BadImage("unpublished",plan.Snapshot(LabCycleStage.Checkpoint));
        BadImage("blank",initial.Snapshot(LabCycleStage.Blank),2);
        BadImage("old",initial.Snapshot(LabCycleStage.Clean));
        BadImage("fractional",initial.Next([moved with{Accessed=T+1},folderRow]).Snapshot(LabCycleStage.Clean));
        BadImage("other-layout",LabCycle.Start(origin,[file]).Snapshot(LabCycleStage.Clean),2);
        var damaged=(byte[])image.Clone();
        damaged[0]^=1;
        BadImage("bad-primary",damaged);
        var layout=LabSingleChunkLayout.For(4);
        int fs=layout.First+(LabCycle.PayloadPages(4)+16)+(data.Length+4095)/4096;
        var opaque=(byte[])image.Clone();
        var page=opaque.AsSpan(fs*4096,4096);
        Require(Apfs.Core.Bytes.Valid(page) && ReadUInt64LittleEndian(page[8..])==1027,"actual root page");
        // Unused bytes do not affect the reader's visible tree. An otherwise
        // valid page with this extra data still differs from a native output.
        page[2048]^=1;
        ulong a=0,b=0;
        for(int i=8;i<page.Length;i+=4){a+=ReadUInt32LittleEndian(page[i..]);b+=a;}
        ulong low=uint.MaxValue-(a+b)%uint.MaxValue;
        WriteUInt64LittleEndian(page,low|((uint.MaxValue-(a+low)%uint.MaxValue)<<32));
        using(var visible=new BufferSource(opaque))
        {
            var choice=new Container(visible).OpenBest();
            var catalog=choice.Read(choice.Volumes.Single());
            choice.CheckSpace(catalog);
            Require(ReopenEntries.Extract(choice,catalog).Length==3,"visible tree alone would accept hidden bytes");
        }
        BadImage("noncanonical",opaque);
        Console.WriteLine("REOPEN  small image and negative cases passed");

        using var large=ChunkVolume.Create(192,origin.Container,origin.Volume,origin.Label,origin.Created);
        using var next=large.Next(T+10000,[new ChunkItem(25,2,"multi",data.Length,(at,part)=>
        {
            data.AsSpan((int)at,part.Length).CopyTo(part);
            return part.Length;
        },T,T+100,T+200,T+300)]);
        string big=Path.Combine(folder,"large.apfs");
        using(var stream=new FileStream(big,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            var buffer=new byte[1<<20];
            for(long at=0;at<next.View.Length;at+=buffer.Length)
            {
                next.View.Read(at,buffer);
                stream.Write(buffer);
            }
        }
        using(var opened=ReopenSource.Open(big,proof with{Bytes=next.View.Length,Xid=2,Sha256=next.View.Sha256()}))
        {
            var item=ReopenEntries.Extract(opened.Selection,opened.Catalog).Single();
            var copy=new byte[data.Length];
            Require(item.Read!(0,copy)==copy.Length && copy.SequenceEqual(data),"192 MiB exact source");
            Import(opened,192,@"\multi");
            opened.Verify();
        }
        // Exercise the multi-chunk publication profile without another large
        // temporary source. An ordinary workspace can save its edited current
        // view into a much smaller, independent APFS container.
        string changes=Path.Combine(folder,"large.apfswork");
        string small=Path.Combine(folder,"shrunken.apfs");
        byte[] patch=[33,44,55,66,77,88];
        string journalSha;
        using(var source=Session.Image(big))
        {
            var mounted=source.Inspect(source.Layout.Single());
            var tree=source.Read(mounted.Selection.Volumes.Single());
            Require(source.CheckSpace().Consistent && !ReopenSource.PublicationProfile(source),
                "do not offer a published save before binding the image");
            string binding=source.WorkspaceIdentity();
            Require(ReopenSource.PublicationProfile(source),"192 MiB native publication recognized");
            using var work=WorkspaceFileGuard.Open(changes,true);
            using var log=new WorkspaceLog(work.Stream,binding,true);
            var live=new WorkspaceTree(tree,log,work.AvailableBytes);
            log.StartFingerprint();
            live.Rename(live.Find(@"\multi")!,@"\相机.bin",false);
            live.Write(live.Find(@"\相机.bin")!,65533,patch);
            journalSha=log.Fingerprint!;
        }
        Reject<InvalidDataException>(()=>NativeImages.Save(big,changes,small,4),"large publication without receipt");
        Require(!File.Exists(small),"refused before output");
        var saved=NativeImages.Save(big,changes,small,4,journalSha);
        Require(saved.Files==1 && saved.DataBytes==65539 && saved.WorkspaceSha256==journalSha &&
            saved.SourceSha256!.Equals(next.View.Sha256(),StringComparison.OrdinalIgnoreCase) &&
            saved.VolumeId!=origin.Volume && saved.ContainerId!=origin.Container &&
            new FileInfo(small).Length==4L<<20,"192 MiB to 4 MiB with a fresh identity");
        using(var check=Session.Image(small))
        {
            var mounted=check.Inspect(check.Layout.Single());
            var tree=check.Read(mounted.Selection.Volumes.Single());
            var item=tree.Root.Descendants().Single();
            var result=new byte[65539];
            tree.Read(item,0,result);
            Require(item.Name=="相机.bin" && item.Length==result.Length && mounted.Container.Latest.Xid==1 &&
                result.AsSpan(0,65533).SequenceEqual(data.AsSpan(0,65533)) && result.AsSpan(65533).SequenceEqual(patch) &&
                check.CheckSpace() is {Complete:true,Consistent:true,BlockedStreams:0},"edited multi-chunk data + extension");
            tree.Verify(true);
        }
        Require(Hash(File.ReadAllBytes(changes))==journalSha && Hash(File.ReadAllBytes(small))==saved.Sha256,
            "input and result digests");
        long used=Directory.EnumerateFiles(folder).Sum(p=>new FileInfo(p).Length);
        Require(used<480L<<20,"bounded new files");
        Console.WriteLine($"PASS  {count-before} reopen checks, bytes={used}, sha256={proof.Sha256}");

        void Import(ReopenSource opened,int mib,string name)
        {
            var seed=NativeImages.Create(Path.Combine(folder,$"blank-{mib}.apfs"),mib,origin.Label);
            using var blank=Session.Image(seed.Path);
            var view=blank.Inspect(blank.Layout.Single());
            var tree=blank.Read(view.Selection.Volumes.Single());
            blank.CheckSpace();
            string binding=blank.WorkspaceIdentity();
            string journal=Path.Combine(folder,$"separate-{mib}.apfswork");
            WorkspaceReceipt receipt;
            using(var target=WorkspaceFileGuard.Open(journal,true))
            using(var log=new WorkspaceLog(target.Stream,binding,true))
            {
                if(mib==4)
                {
                    void RejectBlank(string candidate,string reason,bool review=true)
                    {
                        using var other=Session.Image(candidate);
                        var selection=other.Inspect(other.Layout.Single());
                        other.Read(selection.Selection.Volumes.Single());
                        if(review)other.CheckSpace();
                        string id=review?other.WorkspaceIdentity():binding;
                        using var own=WorkspaceFileGuard.Open(Path.Combine(folder,Guid.NewGuid()+".apfswork"),true);
                        using var fresh=new WorkspaceLog(own.Stream,id,true);
                        var initialReceipt=WorkspaceReceipt.Capture(fresh,own.Stream,id);
                        Reject<InvalidDataException>(()=>opened.ImportInto(other,own,fresh),reason);
                        Require(WorkspaceReceipt.Capture(fresh,own.Stream,id)==initialReceipt,"unchanged on "+reason);
                    }
                    RejectBlank(seed.Path,"unreviewed blank",false);
                    RejectBlank(Save("original",initial.Snapshot(LabCycleStage.Blank)),"reused source UUIDs");
                    RejectBlank(NativeImages.Create(Path.Combine(folder,"label.apfs"),4,"other").Path,"different label");
                    RejectBlank(NativeImages.Create(Path.Combine(folder,"size.apfs"),16,origin.Label).Path,"different size");
                    var almost=File.ReadAllBytes(seed.Path);
                    almost[^1]=1;
                    RejectBlank(Save("altered",almost),"noncanonical blank with identical visible catalog");
                    using var other=WorkspaceFileGuard.Open(Path.Combine(folder,"foreign.apfswork"),true);
                    using var wrong=new WorkspaceLog(other.Stream,new string('C',64),true);
                    Reject<InvalidDataException>(()=>opened.ImportInto(blank,other,log),"unrelated handle");
                    Reject<InvalidDataException>(()=>opened.ImportInto(blank,other,wrong),"wrong blank binding");
                    Reject<OperationCanceledException>(()=>opened.ImportInto(blank,target,log,new(true)),"cancel before copy");
                    Require(log.Generation==0 && log.FileBytes==4096 && wrong.FileBytes==4096,"rejected before append");
                }
                receipt=opened.ImportInto(blank,target,log);
                Require(receipt.Generation==1 && receipt.SourceId==binding && log.Fingerprint==receipt.Sha256,
                    "fully verified independent workspace");
                Reject<InvalidDataException>(()=>opened.ImportInto(blank,target,log),"already imported");
            }
            using var reopened=WorkspaceFileGuard.Open(journal,false);
            using var saved=new WorkspaceLog(reopened.Stream,binding,false);
            Require(WorkspaceReceipt.Capture(saved,reopened.Stream,binding)==receipt,"stable reopened log receipt");
            var replay=new WorkspaceTree(tree,saved,reopened.AvailableBytes);
            int budget=mib<=128?LabCycle.PayloadPages(mib):ChunkLayout.For(mib).VolumeWidth-16;
            replay.Bind(new BlankVolumeAdmission(budget));
            var node=replay.Find(name)!;
            ulong stamp=(ulong)DateTime.UnixEpoch.ToFileTimeUtc()+T/100;
            var copy=new byte[data.Length];
            Require(node.Info.Creation==stamp && node.Info.Write==stamp+1 && node.Info.Change==stamp+2 &&
                node.Info.Access==stamp+3 && replay.Read(node,0,copy)==copy.Length && data.SequenceEqual(copy) &&
                (mib!=4 || replay.Find(@"\empty") is {Folder:false,Length:0} && node.Parent!.Info.Access==stamp+7),
                "file, folder, empty stream, timestamps and content round-trip");
            replay.Write(node,65535,"ok"u8);
            Require(saved.Generation==2 && replay.Read(node,65535,copy.AsSpan(0,2))==2 &&
                copy.AsSpan(0,2).SequenceEqual("ok"u8),"new journal independently editable");
            Require(blank.WorkspaceIdentity()==binding && Convert.FromHexString(blank.ImageCheck!.StoredSha256)
                .AsSpan().SequenceEqual(Convert.FromHexString(seed.Sha256)),"pristine blank");
        }
    }
}

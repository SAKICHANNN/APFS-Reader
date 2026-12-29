using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabCycleOriginTests(string root)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((root=="artifacts" || root==artifacts) && typeof(Suite).Assembly.Location.StartsWith(
            Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "local origin lab runner only");
        using var pin=new InputPath(artifacts);
        string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
        using var scratchPin=new InputPath(scratch);
        string folder=Path.Combine(scratch,"fresh-apfs-"+Guid.NewGuid().ToString("N"));
        CycleCases.Origins(folder);
        Console.WriteLine($"PASS  {count-before} canonical origin checks");
    }

    static partial class CycleCases
    {
        static void OriginEdges(string folder)
        {
            var origin=new LabCycleOrigin(16,new("1dc7d172-4d2d-4f05-b708-14a8fc9c4040"),
                new("81cc5a10-bcfa-417e-ade5-41370490b8b7"),"旅行 · Archive",TimeAt(1)-39);
            var rows=new[]{Item(16,2,"note.txt","new origin\n"u8.ToArray())};
            foreach(var invalid in new[]{origin with{MiB=64},origin with{Container=Guid.Empty},
                origin with{Volume=Guid.Empty},origin with{Volume=origin.Container},
                origin with{Created=0},origin with{Created=long.MaxValue}})
                Reject<InvalidDataException>(()=>LabCycle.Start(invalid,rows),"unsupported origin");
            foreach(string label in new[]{""," x","x ","a:b","a/b","a\\b","a\0b","a\u202eb","\udfff",new string('卷',86)})
                Reject<InvalidDataException>(()=>LabCycle.BlankSha256(origin with{Label=label}),"invalid volume label");
            Require(LabCycle.BlankSha256(origin with{Label=new string('卷',85)}).Length==64,"255 UTF-8 bytes");
            Reject<InvalidDataException>(()=>LabCycle.Start(origin,rows,origin.Created-1),"before creation");
            Reject<InvalidDataException>(()=>LabCycle.Start(origin,rows,ulong.MaxValue),"out of timestamp range");
            var bound=LabCycle.Start(origin,[],(ulong)long.MaxValue-2);
            Reject<InvalidDataException>(()=>bound.Next([]),"default time would overflow");
            Reject<InvalidDataException>(()=>bound.Next([],bound.Modified+1),"no room for unmount time");
            Require(bound.Next([],bound.Modified).Modified==bound.Modified,"explicit nondecreasing upper boundary");

            var plan=LabCycle.Start(origin,rows,TimeAt(3));
            Require(plan.Modified==TimeAt(3) && plan.Origin==origin && plan.PreviousSha256==LabCycle.BlankSha256(origin),
                "explicit volume timestamp");
            Require(plan.Next(rows,plan.Modified).Modified==plan.Modified &&
                plan.Next(rows).Modified==TimeAt(4),"equal timestamp and default after custom time");
            var legacy=new LabCycle(origin,[new(2,"note.txt",rows[0].Data)]);
            var later=legacy.Advance([new(2,"renamed",rows[0].Data)],TimeAt(4));
            Require(legacy.Origin==origin && later.Origin==origin && legacy.Modified==origin.Created+1_000_000_000 &&
                later.Modified==TimeAt(4) && later.PreviousSha256==legacy.FinalSha256,"legacy origin continuity");
            var image=plan.Snapshot(LabCycleStage.Clean);
            Observe(image,[[],rows],2);
            CheckOrigin(image,origin,[0,origin.Created,plan.Modified]);
            Evidence(folder,"fixed.apfs",image,rows);
        }

        // Inspect exact nanoseconds, including the formatter and unmount
        // timestamps, without round-tripping through DateTime or FILETIME.
        static void CheckOrigin(byte[] image,LabCycleOrigin origin,ulong[] stamps)
        {
            using var source=new BufferSource(image);
            var box=new Container(source);
            Require(box.Uuid==origin.Container && source.Length==(long)origin.MiB<<20,"container recipe");
            foreach(var cp in box.Checkpoints)
            {
                var view=box.Inspect(cp);
                var catalog=view.Read(view.Volumes.Single());
                var volume=catalog.Volume;
                int xid=(int)cp.Xid;
                ulong modified=stamps[xid];
                ulong rootTime=stamps[Math.Min(xid,3)]; // later edits are confined to children
                var page=image.AsSpan(checked((int)volume.Block*B),B);
                var root=catalog.Root.Inode!;
                Require(volume.Uuid==origin.Volume && volume.Name==origin.Label &&
                    U64(page,304)==origin.Created && U64(page,312)==1 && U64(page,256)==modified &&
                    U64(page,64)==(xid==1?modified:modified+2) && root.Created.Word==origin.Created &&
                    root.Accessed.Word==origin.Created && root.Modified.Word==rootTime && root.Changed.Word==rootTime,
                    "format identity, volume name and root timestamps "+xid);
                for(int at=320,g=xid;g>=2 && at<704;at+=48,g--)
                    Require(U64(page,at+32)==stamps[g]+1 && U64(page,at+40)==(ulong)g,"modifier history "+g);
            }
        }

        static LabCycleRevision[] OriginRows(ulong created,int xid)
        {
            ulong time=created+(ulong)xid*100_000;
            ulong first=created+1000;
            var data=new byte[xid==2?65543:xid==5?17:4051];
            for(int i=0;i<data.Length;i++)data[i]=(byte)((i*29+(xid==4?3:xid))%251);
            return [new(16,2,xid==2?"inbox":"Album",null,first,time,time+100,time+200),
                new(xid==5?18UL:17UL,16,xid>=4?"final.bin":"draft.bin",data,
                    xid==5?time-500:first+100,time+300,time+400,time+500)];
        }

        static void EditOrigin(WorkspaceTree tree,LabCycleRevision[] rows,int xid)
        {
            switch(xid)
            {
                case 2:
                    tree.Create(@"\inbox",true,0);
                    tree.Create(@"\inbox\draft.bin",false,0);
                    break;
                case 3:tree.Rename(tree.Find(@"\inbox")!,@"\Album",false);break;
                case 4:tree.Rename(tree.Find(@"\Album\draft.bin")!,@"\Album\final.bin",false);break;
                case 5:
                    tree.Delete(tree.Find(@"\Album\final.bin")!);
                    tree.Create(@"\Album\final.bin",false,0);
                    break;
            }
            var directory=tree.Find(@"\"+rows[0].Name)!;
            var file=tree.Find(directory.Path+@"\"+rows[1].Name)!;
            if(xid!=4)
            {
                tree.Resize(file,0);
                tree.Write(file,0,rows[1].Data!);
            }
            static ulong Windows(ulong ns)=>(ulong)DateTime.UnixEpoch.ToFileTimeUtc()+ns/100;
            void Set(WorkspaceTree.Node node,LabCycleRevision r)=>tree.Basic(node,uint.MaxValue,
                Windows(r.Created),Windows(r.Accessed),Windows(r.Modified),Windows(r.Changed));
            Set(file,rows[1]);
            Set(directory,rows[0]);
        }

        internal static void Origins(string folder)
        {
            if(!CreateCycleDirectory(folder,0))throw new IOException("Cannot create test folder.");
            using var outputPin=new InputPath(folder);
            Console.WriteLine("FRESH  "+Path.GetFileName(folder));
            OriginEdges(folder);
            string work=CreateWorkspaceDirectory();
            using var workPin=new InputPath(work);
            const string label="本地 · Café 📷";
            string Name(int xid)=>"origin-"+xid+".apfs";
            string PathAt(int xid)=>Path.Combine(folder,Name(xid));
            var seed=NativeImages.Create(PathAt(1),4,label);
            using(var receipt=new FileStream(PathAt(1)+".json",FileMode.CreateNew,FileAccess.Write,FileShare.None))
                JsonSerializer.Serialize(receipt,new FreshReceipt(Name(1),seed.Sha256,[]));
            Console.WriteLine(Name(1)+"  "+seed.Sha256);
            using var original=new ImageSource(PathAt(1));
            var bytes=new byte[4<<20];
            original.Read(0,bytes);
            using var initial=new BufferSource(bytes);
            var box=new Container(initial);
            var view=box.OpenBest();
            var catalog=view.Read(view.Volumes.Single());
            var origin=new LabCycleOrigin(4,box.Uuid,catalog.Volume.Uuid,catalog.Volume.Name,catalog.Root.Inode!.Created.Word);
            Require(origin.Container==seed.ContainerId && origin.Volume==seed.VolumeId && origin.Label==label &&
                origin.Created%100==0 && LabCycle.BlankSha256(origin)==seed.Sha256 && Hash(bytes)==seed.Sha256 &&
                LabCycle.Start(origin,[]).Snapshot(LabCycleStage.Blank).AsSpan().SequenceEqual(bytes),
                "NativeImages.Create matches canonical reconstruction byte for byte");

            ulong time=origin.Created;
            ulong[] stamps=[0,time,time+1_345_678_901,time+2_345_678_901,time+4_123_456_789,time+5_123_456_789];
            LabCycleRevision[][] rows=[[],OriginRows(time,2),OriginRows(time,3),OriginRows(time,4),OriginRows(time,5)];
            LabCycle? prior=null;
            for(int xid=2;xid<=5;xid++)
            {
                using var session=Session.Image(PathAt(xid-1));
                var pre=session.Inspect(session.Layout.Single());
                session.Read(pre.Selection.Volumes.Single());
                Require(session.CheckSpace().Consistent,"origin source space");
                string identity=session.WorkspaceIdentity();
                using var pin=WorkspaceFileGuard.Open(Path.Combine(work,$"edit-{xid}.apfswork"),true);
                using var log=new WorkspaceLog(pin.Stream,identity,true);
                var tree=new WorkspaceTree(session.Catalog!,log,pin.AvailableBytes);
                EditOrigin(tree,rows[xid-1],xid);
                var receipt=WorkspaceReceipt.Capture(log,pin.Stream,identity);
                if(prior==null)
                {
                    foreach(var wrong in new[]{origin with{MiB=16},origin with{Volume=Guid.NewGuid()},
                        origin with{Container=Guid.NewGuid()},origin with{Label=label+"!"},origin with{Created=time+1}})
                        Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(wrong,session,tree,pin),"foreign recipe");
                    Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(4,session,tree,pin),"fixed fixture mismatch");
                    Reject<InvalidDataException>(()=>LabWorkspaceCycle.Start(origin,session,tree,pin,modified:time-1),
                        "backdated initial revision");
                }
                else
                {
                    Reject<InvalidDataException>(()=>LabWorkspaceCycle.Advance(prior,session,tree,pin,modified:prior.Modified-1),
                        "backdated workspace");
                    if(xid==3)
                    {
                        var other=LabCycle.Start(origin with{Container=Guid.NewGuid()},rows[1],stamps[2]);
                        Reject<InvalidDataException>(()=>LabWorkspaceCycle.Advance(other,session,tree,pin),"different lineage");
                        var sibling=LabCycle.Start(origin,rows[1],stamps[2]+1);
                        Require(sibling.Modified/100==prior.Modified/100 && sibling.FinalSha256!=prior.FinalSha256,
                            "different native nanoseconds within a single Windows tick");
                        Reject<InvalidDataException>(()=>LabWorkspaceCycle.Advance(sibling,session,tree,pin),
                            "same origin, XID, tree and FILETIME but different full image");
                    }
                }
                ulong? chosen=xid%2==0?stamps[xid]:null;
                var cycle=prior==null?LabWorkspaceCycle.Start(origin,session,tree,pin,expected:receipt.Sha256,modified:chosen):
                    LabWorkspaceCycle.Advance(prior,session,tree,pin,expected:receipt.Sha256,modified:chosen);
                var direct=prior==null?LabCycle.Start(origin,rows[xid-1],stamps[xid]):prior.Next(rows[xid-1],stamps[xid]);
                Require(cycle.Origin==origin && cycle.Generation==xid && cycle.Modified==stamps[xid] &&
                    cycle.PreviousSha256==(prior?.FinalSha256??seed.Sha256) && cycle.FinalSha256==direct.FinalSha256 &&
                    receipt==WorkspaceReceipt.Capture(log,pin.Stream,identity),"source, log, time and direct plan agree");
                var image=ReplayPlan(cycle,bytes);
                Require(image.AsSpan().SequenceEqual(direct.Snapshot(LabCycleStage.Clean)),
                    "workspace and direct plans produced byte-identical images");
                CheckOrigin(image,origin,stamps);
                Observe(image,rows,xid);
                Evidence(folder,Name(xid),image,rows[xid-1]);
                prior=cycle;
                bytes=image;
            }
            using var final=new ImageSource(PathAt(5));
            var check=new byte[bytes.Length];
            final.Read(0,check);
            Require(check.AsSpan().SequenceEqual(bytes) && final.SameFile,"final on-disk image");
            original.Read(0,check);
            Require(Hash(check)==seed.Sha256 && original.SameFile,"original blank preserved");
        }
    }
}

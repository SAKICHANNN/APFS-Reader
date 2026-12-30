using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ChunkActiveImageTests(string root,bool refusal,int mib=192,int sector=0)
    {
        int before=count;
        CycleCases.ChunkStages(root,refusal,mib,sector);
        Console.WriteLine($"PASS  {count-before} physical staging checks on synthetic multi-chunk images");
    }

    static partial class CycleCases
    {
        internal static void ChunkStages(string root,bool refusal,int mib,int sector)
        {
            string project=Environment.CurrentDirectory;
            Require(root=="artifacts" && DriverLabLocation.Allowed(project) &&
                typeof(Suite).Assembly.Location.StartsWith(Path.Combine(project,"tests","bin")+
                Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"own checkout only");
            using var art=new InputPath(Path.Combine(project,root));
            using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
            string folder=Path.Combine(scratch.Folder,"fresh-apfs-"+Guid.NewGuid().ToString("N"));
            if(!CreateCycleDirectory(folder,0))throw new IOException("New test folder required.");
            using var pin=new InputPath(folder);
            Console.WriteLine("FRESH  "+Path.GetFileName(folder));
            string Here(string name)=>Path.Combine(folder,name);
            Require(mib is 192 or 512 or 1024 && new DriveInfo(project[..3]).AvailableFreeSpace>
                (2L*mib<<20)+(2L<<30),"supported scratch profile with free-space reserve");
            Console.WriteLine($"PROFILE  {mib} MiB");
            var clock=Stopwatch.StartNew();
            var disk=sector==0?null:NativeDiskLayout.New(sector,(long)mib<<20);
            string path=Here(disk==null?"native.apfs":"native.img");
            if(refusal)
            {
                using var model=ChunkVolumeCases.Create(mib);
                using var foreign=ChunkVolumeCases.Create(mib);
                using var wrong=ChunkVolumeCases.Next(foreign,2);
                Require(model.View.Sha256()==foreign.View.Sha256() && !wrong.Follows(model.VersionToken),
                    "same blank bytes do not convey predecessor authority");
                Reject<OperationCanceledException>(()=>FreshImageFile.StartChunks(path,model,out _,new(true),disk),
                    "cancel prior to creation");
                Require(!Directory.EnumerateFileSystemEntries(folder).Any(),"no early file creation");
                using var staged=FreshImageFile.StartChunks(path,model,out var first,disk:disk);
                first.Dispose();
                Reject<InvalidDataException>(()=>staged.ReviseChunks(model,wrong),
                    "wrong generation cannot reach the sink");
                Reject<InvalidOperationException>(()=>staged.Commit(),"failed revision is not publishable");
                Require(!File.Exists(path) && File.Exists(staged.PartialPath),"unpublished bytes preserved");
                // Inject storage faults through this test's own still-open
                // temporary file. The product has no injection or reopen API.
                void Fault(string mode)
                {
                    string target=Here("never-"+mode+(disk==null?".apfs":".img"));
                    using var origin=ChunkVolumeCases.Create(mib);
                    using var revision=ChunkVolumeCases.Next(origin,2);
                    using var owned=FreshImageFile.StartChunks(target,origin,out var reader,disk:disk);
                    using var firstReader=reader;
                    string untouched=owned.Sha256;
                    void Flip(long at)
                    {
                        var field=typeof(FreshImageFile).GetField("guard",System.Reflection.BindingFlags.Instance|
                            System.Reflection.BindingFlags.NonPublic)!;
                        var storage=(WorkspaceFileGuard)field.GetValue(owned)!;
                        string partial=owned.PartialPath;
                        Require(storage.PartialPath==partial && Path.GetDirectoryName(partial)==folder &&
                            partial.EndsWith(".partial",StringComparison.Ordinal) && !File.Exists(target) &&
                            mib==192 && storage.Stream.Length==(disk?.DiskBytes??192L<<20),"only this synthetic unpublished stage");
                        storage.VerifyStage();
                        var stream=storage.Stream;
                        stream.Position=at;
                        int b=stream.ReadByte();
                        Require(b>=0,"test byte present");
                        stream.Position=at;
                        stream.WriteByte((byte)(b^0x40));
                        stream.Flush(true);
                        storage.VerifyStage();
                    }
                    switch(mode)
                    {
                        case "primary-slack":
                            firstReader.Dispose();
                            Flip(disk!.PartitionStart-1);
                            Reject<InvalidDataException>(()=>owned.ReviseChunks(origin,revision),
                                "immutable padding before revision");
                            break;
                        case "secondary-slack":
                            firstReader.Dispose();
                            using(var current=owned.ReviseChunks(origin,revision))
                            {
                                string expected=owned.FinishChunks(revision,current);
                                Require(owned.FinalDiskDigest()!=expected,"two independent digests");
                                Flip(disk!.PartitionStart+disk.PartitionBytes);
                                Reject<InvalidDataException>(()=>owned.CommitChunks(revision,expected),
                                    "tail changed after final proof");
                            }
                            break;
                        case "early-digest":
                            Reject<InvalidOperationException>(()=>owned.FinalDiskDigest(),
                                "cannot finalize the outer file before the partition");
                            break;
                        case "before":
                            firstReader.Dispose();
                            Flip((1<<20)-3);
                            Reject<InvalidDataException>(()=>owned.ReviseChunks(origin,revision),
                                "reject unexpected data adjacent to a staged write");
                            break;
                        case "same":
                            Flip(208);
                            Reject<InvalidDataException>(()=>owned.InspectChunks(origin,reader),
                                "same generation rechecks the real stage");
                            break;
                        case "end":
                            firstReader.Dispose();
                            using(var changed=owned.ReviseChunks(origin,revision))
                            {
                                Reject<InvalidOperationException>(()=>_=owned.Sha256,"no digest before final proof");
                                Flip((192L<<20)-1);
                                Reject<InvalidDataException>(()=>owned.FinishChunks(revision,changed),
                                    "whole-file check covers untouched trailing space");
                            }
                            break;
                        case "commit":
                            string hash=owned.FinishChunks(origin,reader);
                            Require(hash==untouched,"drain the blank stage");
                            firstReader.Dispose();
                            Flip((192L<<20)-37);
                            Reject<InvalidDataException>(()=>owned.CommitChunks(origin,hash),
                                "late change before publish");
                            break;
                        case "unfinished":
                            firstReader.Dispose();
                            Reject<InvalidDataException>(()=>owned.CommitChunks(origin,untouched),
                                "known SHA is not authority to bypass drain");
                            break;
                        default:throw new InvalidOperationException();
                    }
                    Reject<InvalidOperationException>(()=>owned.Commit(),"faulted stage cannot publish");
                    Require(!File.Exists(target) && File.Exists(owned.PartialPath),"the damaged stage remains unpublished");
                    Console.WriteLine("BLOCKED  "+mode);
                }
                foreach(string fault in disk==null?new[]{"before","same","end","commit","unfinished"}:
                    new[]{"primary-slack","secondary-slack","early-digest"})Fault(fault);
                return;
            }

            var seed=NativeImages.Create(NativeVolumes.BasePath(path),mib,"读写 · Windows");
            string journal=NativeVolumes.WorkspacePath(path);
            using var session=Session.Image(seed.Path);
            var selection=session.Inspect(session.Layout.Single());
            var c=session.Read(selection.Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"blank allocation");
            string source=session.WorkspaceIdentity();
            Console.WriteLine($"BASE  {clock.Elapsed.TotalSeconds:F2}s");
            var data=new byte[(1<<20)+73];
            new Random(4003).NextBytes(data);
            var edited=data[..88749];
            string final,partitionDigest;
            using(var guard=WorkspaceFileGuard.Open(journal,true))
            using(var log=new WorkspaceLog(guard.Stream,source,true))
            {
                var tree=new WorkspaceTree(c,log,guard.AvailableBytes);
                using var image=new ChunkActiveImage(path,session,tree,guard,disk:disk);
                Require(image.State is {Xid:1,Generation:0} && !File.Exists(path) &&
                    image.ContainerId!=seed.ContainerId && image.Volume!=seed.VolumeId,"new and private");
                Console.WriteLine($"OPEN  {clock.Elapsed.TotalSeconds:F2}s");
                var sourceField=typeof(ChunkActiveImage).GetField("current",
                    System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!;
                byte[]? opening=null;
                void Flush(int xid,bool last=false)
                {
                    var start=clock.Elapsed;
                    image.Flush(last);
                    // Read the real stage through its existing read-only view.
                    // The raw header stays byte-identical until the final drain.
                    var actual=(ISource)sourceField.GetValue(image)!;
                    var header=new byte[4096];
                    actual.Read(0,header);
                    opening??=header;
                    var box=new Container(actual);
                    Require(box.Latest.Xid==(ulong)xid && box.Log.IsEmpty &&
                        System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(16))==
                        (last?(ulong)xid:1) && header.AsSpan().SequenceEqual(opening)!=last,
                        "the checkpoint advances independently of the clean copy");
                    Require(image.State.Xid==xid && image.State.Generation==tree.Generation &&
                        !File.Exists(path),"exact unpublished checkpoint");
                    Require(image.Disk==disk && (image.DiskSha256!=null)==(last && disk!=null),
                        "no preliminary whole-disk publication");
                    if(xid is 8 or 9)
                    {
                        var write=image.LastPayload;
                        Require(write==(22L*4096,4096L,1),"single changed page in a reused native slot");
                        Console.WriteLine($"PAYLOAD  XID {xid} verified={write.Compared} submitted={write.Written} runs={write.Runs}");
                    }
                    if(!last && xid>1)
                        Reject<InvalidOperationException>(()=>_=image.State.Sha256,"no provisional full digest");
                    Console.WriteLine($"FLUSH  XID {xid} gen {tree.Generation} in {(clock.Elapsed-start).TotalSeconds:F4}s final={last}");
                }
                Flush(1);
                tree.Create(@"\资料",true,0);
                var file=tree.Create(@"\资料\草稿.bin",false,0);
                tree.Write(file,0,data.AsSpan(0,1<<20));
                tree.Write(file,1<<20,data.AsSpan(1<<20));
                Flush(2);
                tree.Rename(file,@"\资料\新版本.bin",false);
                tree.Resize(file,edited.Length);
                Flush(3);
                var checkpoint=image.State;
                file.DeletePending=true;
                Flush(3);
                Require(checkpoint==image.State,"pending delete remains reversible");
                var old=tree.Create(@"\old.bin",false,0);
                Flush(4);
                file.DeletePending=false;
                tree.Delete(old);
                tree.Create(@"\零字节.txt",false,0);
                Flush(5);
                for(int xid=6;xid<=9;xid++)
                {
                    edited[^1]=(byte)xid;
                    tree.Write(file,edited.Length-1,edited.AsSpan(edited.Length-1));
                    Flush(xid,xid==9);
                }
                partitionDigest=image.State.Sha256;
                final=image.DiskSha256??partitionDigest;
                image.Commit();
                Require(File.Exists(path),"published after full drain and commit");
                Reject<InvalidDataException>(image.Commit,"publish exactly once");
            }
            static void Receipt(string file,string sha,params (string Path,byte[] Data)[] all)
            {
                using var actual=File.OpenRead(file);
                Require(Convert.ToHexString(SHA256.HashData(actual))==sha,"on-disk SHA-256");
                var info=new {Image=Path.GetFileName(file),SHA256=sha,
                    Files=all.Select(item=>new {OriginalPath=item.Path,Size=item.Data.Length,SHA256=Hash(item.Data)})};
                using var log=new FileStream(file+".json",FileMode.CreateNew,FileAccess.Write,FileShare.None);
                JsonSerializer.Serialize(log,info);
                log.Flush(true);
                Console.WriteLine($"IMAGE  {Path.GetFileName(file)} {sha}");
            }
            using(var reopened=Session.Image(path))
            {
                var view=reopened.Inspect(reopened.Layout.Single());
                var result=reopened.Read(view.Selection.Volumes.Single());
                Require(result.Volume.Xid==9 && reopened.CheckSpace().Consistent && result.Stats.ReadableFiles==2 &&
                    Contents(result,@"资料\新版本.bin").SequenceEqual(edited),"normal reader reopen");
                Reject<InvalidDataException>(()=>ChunkActiveImage.Blank(reopened),"published image is never a blank");
            }
            if(disk!=null)
            {
                var copy=NativeVolumes.InspectPreviousDisk(path,final);
                Require(copy.Disk==disk && copy.Sha256==final && copy.PartitionSha256==partitionDigest &&
                    final!=partitionDigest && copy.MiB==mib && copy.Xid==9 && copy.DataBytes==edited.Length &&
                    copy.Files==2 && copy.Folders==1 && !copy.CanContinueWith(null),"whole disk import plan");
                using var reader=ReopenSource.Open(path,copy.Previous.Expected,default);
                Reject<InvalidDataException>(()=>reader.PrepareChunks(),"raw history never copies a partition table");
                Console.WriteLine($"GPT  {sector} {mib} {partitionDigest} {final}");
            }
            Require(session.WorkspaceIdentity()==source,"input unchanged");
            Receipt(path,final,("/资料/新版本.bin",edited),("/零字节.txt",[]));
            Receipt(seed.Path,seed.Sha256);
            Console.WriteLine($"TOTAL  {clock.Elapsed.TotalSeconds:F2}s");
        }
    }
}

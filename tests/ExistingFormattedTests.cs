using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Runtime.InteropServices;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Optional cross-formatter test. Only a bounded, empty synthetic image
    // from a binary pipe. No input pathname, mount or physical device.
    public static void ExistingFormatted(int mib)
    {
        Require(mib is 4 or 16 && Console.IsInputRedirected && Console.IsOutputRedirected &&
            DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline formatter test");
        using var pipe=Console.OpenStandardInput();
        byte[] bytes=new byte[mib<<20];
        pipe.ReadExactly(bytes);
        Require(pipe.ReadByte()==-1,"extra input");
        var seed=new ExistingVolume(bytes);
        Require(seed.Volume.Name=="Independent" && seed.Checkpoint.Xid==1 && seed.DataPages==0 &&
            seed.Volume.FileCount==0 && !seed.View.Root.Descendants().Any(),"expected empty formatter control");
        using var scratch=new InputPath(Path.GetFullPath(Path.Combine("artifacts","scratch")));
        using var folder=new InputPath(ExistingScratch("formatted-"));
        Require(Path.GetDirectoryName(folder.Folder)==scratch.Folder &&
            !Directory.EnumerateFileSystemEntries(folder.Folder).Any(),"private test directory");
        MountRuntime.Prepare();
        string input=Path.Combine(folder.Folder,"source.apfs");
        WriteSeed(input,bytes);
        WorkspaceCalls.Formatted(folder.Folder,input,CopyHash(input));
        Require(File.ReadAllBytes(input).SequenceEqual(bytes),"input is unchanged");
    }

    static partial class WorkspaceCalls
    {
        static void PutControl(WorkspaceFileSystem fs,object node,object handle,byte[] data,ulong at)
        {
            var memory=GCHandle.Alloc(data,GCHandleType.Pinned);
            try
            {
                Require(fs.Write(node,handle,memory.AddrOfPinnedObject(),at,(uint)data.Length,
                    false,false,out uint written,out _)==0 && written==data.Length,"complete callback");
            }
            finally{memory.Free();}
        }

        static void ReadControl(WorkspaceFileSystem fs,object node,object handle,byte[] expected)
        {
            var data=new byte[expected.Length+1];
            var memory=GCHandle.Alloc(data,GCHandleType.Pinned);
            try
            {
                Require(fs.Read(node,handle,memory.AddrOfPinnedObject(),0,(uint)data.Length,out uint read)==0 &&
                    read==expected.Length && data.AsSpan(0,expected.Length).SequenceEqual(expected),
                    "active handle data and EOF");
            }
            finally{memory.Free();}
        }

        internal static void Formatted(string root,string input,string original)
        {
            var plan=NativeVolumes.PreviewCopy(input,Path.Combine(root,"saved.apfs"),original);
            Require(RunFormatter(plan,root,false)==0,"completed formatter control");
        }

        // Keep the journal, dispatcher and an open handle alive through
        // process teardown in the opt-in interruption case only.
        static object[]? unfinishedControl;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static int RunFormatter(NativeCopyPlan plan,string root,bool interrupt)
        {
            string input=plan.Image,output=plan.Destination,journal=plan.Workspace,original=plan.SourceSha256;
            var disk=plan.SourceDisk;
            string replay=Path.Combine(root,disk==null?"replay.apfs":"replay.img");
            var first=new byte[131089];
            for(int i=0;i<first.Length;i++)first[i]=(byte)((i*73+31)&255);
            var second=first.ToArray();
            "done"u8.CopyTo(second.AsSpan(65534));
            const string draft=@"\draft.bin",final=@"\result.bin";
            string digest,saved,partition;
            var request=Wire(new("open",Request:plan.Request('q'))).Request!.Validate(true);
            Require(unfinishedControl==null,"one interruption per test process");
            var host=Session.Image(input);
            try
            {
                var (_,_,volume)=request.SelectVolume(host,default);
                var catalog=host.Read(volume);
                Require(host.CheckSpace().Consistent && volume.Xid==1 && volume.FileCount==0 &&
                    !catalog.Root.Descendants().Any(),"empty control at first checkpoint");
                var (pin,log,tree,image)=NativeVolumes.PrepareExisting(request,host,default);
                try
                {
                    var counters=new MountCounters();
                    var fs=new WorkspaceFileSystem(tree,123,counters,counters.Fail,pending:true,publish:image.Flush);
                    var initial=new DriveStatus
                    {
                        SessionId=Guid.NewGuid(),HostPid=Environment.ProcessId,Letter='Q',StartedUtc=DateTimeOffset.UtcNow,
                        SourceKind="image",SourceName=Path.GetFileName(input),VolumeName=volume.Name,
                        ContainerId=plan.ContainerId,VolumeId=volume.Uuid,VolumeSerialNumber=123,VolumeXid=volume.Xid,
                        Checkpoint=volume.Xid,Partition=1,Capacity=catalog.Capacity,ReadOnly=false,
                        WorkspaceName=Path.GetFileName(journal)
                    };
                    DriveStatus Sample(bool ending)=>Wire(new("state",Status:NativeVolumes.Describe(
                        initial.SampleWorkspace(counters,log,tree.ReportedFreeBytes,ending),image,tree,ending))).Status!;
                    var ready=Sample(false);
                    Require(NativeVolumes.Ready(request,ready),"formatter ready");
                    fs.Activate();
                    Require(fs.Create(draft,0,Edit,0,[],0,out var n,out var h,out _,out _)==0,"create draft");
                    PutControl(fs,n,h,first,0);
                    Require(fs.Flush(n,h,out _)==0 && image.State.Xid==2,"first save "+counters.LastError);
                    PutControl(fs,n,h,second[65534..65538],65534);
                    Require(fs.Flush(null!,null!,out _)==0 && image.State.Xid==3,"edit across pages "+counters.LastError);
                    ReadControl(fs,n,h,second);
                    Require(fs.Rename(n,h,draft,final,false)==0 && !File.Exists(output),"pending rename");
                    if(interrupt)
                    {
                        string stage=Path.GetFileName(System.IO.Directory.GetFiles(root,".apfs-*.partial").Single());
                        digest=log.Fingerprint!;
                        log.VerifyCommitted(default,digest);
                        Require(tree.Generation==image.State.Generation+1 && image.State.WholeDigest==null,
                            "journal leads the last checkpoint");
                        Console.WriteLine($"FORMAT-EXIT  {Path.GetFileName(root)} {stage} {original} {digest}");
                        Console.Out.Flush();
                        unfinishedControl=[host,pin,log,tree,image,fs,n,h];
                        return 73;
                    }
                    fs.Cleanup(n,h,final,0);
                    fs.Close(n,h);
                    Require(fs.Drain() && image.State.Xid==4 && !File.Exists(output),
                        "publish rename "+counters.LastError);
                    digest=log.Fingerprint!;
                    partition=image.State.Sha256;
                    saved=image.DiskSha256??partition;
                    Require((disk==null)==(partition==saved),"whole-file digest scope");
                    var ended=Sample(true);
                    Require(NativeVolumes.HasPublicationReceipt(ended) && DriveController.SameDrive(ready,ended) &&
                        ended.NativeSha256==partition && ended.NativeDiskSha256==image.DiskSha256 &&
                        NativeVolumes.HasDiskPublication(ended)==(disk!=null),"formatter publication");
                    image.Commit();
                }
                finally
                {
                    if(unfinishedControl==null)
                    {
                        using(pin)
                        using(log)
                            image.Dispose();
                    }
                }
            }
            finally{if(unfinishedControl==null)host.Dispose();}

            void Check(string path,ulong[] versions)
            {
                using var file=new ImageSource(path);
                ISource data=file;
                if(disk!=null)
                {
                    var inspected=GptEnvelope.Inspect(file);
                    Require(inspected.Layout.SectorBytes==disk.SectorBytes &&
                        inspected.Layout.PartitionBytes==disk.PartitionBytes &&
                        inspected.Layout.DiskId!=disk.DiskId && inspected.Layout.PartitionId!=disk.PartitionId &&
                        (path!=output || inspected.Layout==request.NativeDisk),"exact GPT geometry and new IDs");
                    data=inspected.Partition.Open(file);
                }
                var box=new Container(data);
                Require(box.Log.IsEmpty && box.Checkpoints.Select(p=>p.Xid).SequenceEqual(versions),"formatter history");
                foreach(var point in box.Checkpoints)
                {
                    var selected=box.Inspect(point);
                    var view=selected.Read(selected.Volumes.Single());
                    Require(selected.CheckSpace(view).Consistent,"retained allocation map");
                    if(point.Xid==1)Require(!view.Root.Descendants().Any(),"empty original");
                    else
                    {
                        bool active=path==output && point.Xid<4;
                        Require(view.Root.Descendants().Count()==1 &&
                            Contents(view,active?"draft.bin":"result.bin").SequenceEqual(
                                active && point.Xid==2?first:second),"retained file name and bytes");
                    }
                }
            }

            Check(output,[4,3,2]);
            if(disk!=null)
            {
                var copy=NativeImages.SaveDiskRevision(input,journal,replay,digest);
                Check(replay,[2,1]);
                Require(copy.SourceSha256==original && copy.WorkspaceSha256==digest &&
                    CopyHash(input)==original && CopyHash(journal)==digest && CopyHash(output)==saved &&
                    CopyHash(replay)==copy.Sha256 && copy.Layout.DiskId!=request.NativeDisk!.DiskId &&
                    copy.Layout.PartitionId!=request.NativeDisk.PartitionId,"formatter disk receipts");
                Console.WriteLine($"FORMATTED-DISK  {Path.GetFileName(root)} {disk.SectorBytes} {disk.PartitionBytes} "+
                    $"{original} {plan.SourcePartitionSha256} {digest} {saved} {partition} {copy.Sha256} {copy.PartitionSha256}");
                return 0;
            }
            var result=NativeImages.SaveRevision(input,journal,replay,digest);
            Check(replay,[2,1]);
            Require(result.SourceSha256==original && result.WorkspaceSha256==digest &&
                CopyHash(input)==original && CopyHash(journal)==digest && CopyHash(output)==saved &&
                CopyHash(replay)==result.Sha256,"formatter test receipts");
            Console.WriteLine($"FORMATTED  {Path.GetFileName(root)} {original} {digest} {saved} {result.Sha256}");
            return 0;
        }
    }
}

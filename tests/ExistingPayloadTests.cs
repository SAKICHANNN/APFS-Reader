using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    // No caller-supplied paths. Leave originals, journal and both results
    // in a private synthetic folder for independent verification.
    public static void ExistingPayload(bool cumulative,int mib)
    {
        Require((mib is 1024 or 4096 || cumulative && mib==16384) &&
            DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"dedicated checkout");
        using var scratch=new InputPath(Path.GetFullPath(Path.Combine("artifacts","scratch")));
        using var folder=new InputPath(ExistingScratch(cumulative?"aggregate-":"payload-"));
        string root=folder.Folder;
        Require(Path.GetDirectoryName(root)==scratch.Folder && !Directory.EnumerateFileSystemEntries(root).Any() &&
            new DriveInfo(root[..3]).AvailableFreeSpace>(mib==16384?5L:mib==4096 && !cumulative?4L:3L)<<30,"empty NTFS folder and free space");
        MountRuntime.Prepare();
        int before=count;
        WorkspaceCalls.WritePayload(root,cumulative,mib);
        Console.WriteLine($"PASS  {count-before} stored payload checks");
    }

    static partial class WorkspaceCalls
    {
        const int Boundary=128<<20;
        static ReadOnlySpan<byte> Change=>[17,63,97,213];

        static string PayloadSource(string path,int mib)
        {
            using var empty=GeneratedBase(ChunkLayout.For(mib));
            var seed=ExistingVolume.InspectGenerated(empty);
            var layout=new ExistingVolume.CopyLayout(seed);
            Require(layout.RequiredBytes<=16L<<20,"bounded seed");
            using var image=FreshImageFile.CreateCopy(path,layout);
            var buffer=new byte[ExistingVolume.CopyLayout.Unit];
            for(long at=0;at<seed.Length;at+=buffer.Length)
            {
                seed.CopyTo(at,buffer);
                image.Append(buffer);
            }
            using(var view=image.Seal())Require(new Container(view).Latest.Xid==1,"empty APFS source");
            image.Commit();
            return layout.Digest;
        }

        static void Fill(Span<byte> data,int offset,bool modified)
        {
            for(int pos=0;pos<data.Length;pos+=256)
            {
                int at=offset+pos;
                int seed=41*(at>>16)+17*(at>>24)+(at>>8);
                var block=data.Slice(pos,256);
                for(int i=0;i<block.Length;i++)block[i]=unchecked((byte)(i*73+seed));
            }
            if(!modified)return;
            for(int i=0;i<Change.Length;i++)
            {
                int pos=Boundary-2+i-offset;
                if(pos>=0 && pos<data.Length)data[pos]=Change[i];
            }
        }

        static void CheckPayload(string path,bool replay,bool cumulative,long portion)
        {
            long aggregate=2*portion-Bs;
            using var file=new ImageSource(path);
            var box=new Container(file);
            var expected=new byte[MiB];
            var actual=new byte[MiB];
            Require(box.Log.IsEmpty && box.Checkpoints.Select(x=>x.Xid).SequenceEqual(
                replay?new ulong[]{2,1}:new ulong[]{4,3,2}),"saved history");
            foreach(var cp in box.Checkpoints)
            {
                var selected=box.Inspect(cp);
                var tree=selected.Read(selected.Volumes.Single());
                Require(selected.CheckSpace(tree).Consistent,"allocation state");
                var item=tree.Find("data.bin");
                if(cp.Xid==1)
                {
                    Require(item==null,"blank generation");
                    continue;
                }
                bool full=replay || cp.Xid>=3;
                bool final=replay || cp.Xid==4;
                long length=!full?0:cumulative && final?aggregate:portion;
                Require(item?.ObjectId==16 && item.Length==length,"stream size and ID");
                for(long at=0;at<length;at+=actual.Length)
                {
                    int take=(int)Math.Min(actual.Length,length-at);
                    if(cumulative)
                    {
                        Array.Clear(expected);
                        if(at==0)expected[0]=87;
                        if(at==portion-MiB)Change[..2].CopyTo(expected.AsSpan(MiB-2));
                        if(final)
                        {
                            if(at==portion)Change[2..].CopyTo(expected);
                            if(at+take==length)expected[take-1]=251;
                        }
                    }
                    else Fill(expected,checked((int)at),final);
                    tree.Read(item!,at,actual.AsSpan(0,take));
                    Require(actual.AsSpan(0,take).SequenceEqual(expected.AsSpan(0,take)),"stored bytes at "+at);
                }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void WritePayload(string root,bool cumulative,int mib)
        {
            long portion=mib switch{16384=>2L<<30,4096=>512L<<20,_=>256L<<20};
            long aggregate=2*portion-Bs;
            string input=Path.Combine(root,"source.apfs"),output=Path.Combine(root,"saved.apfs");
            string replay=Path.Combine(root,"replay.apfs");
            long length=cumulative?aggregate:portion;
            Console.WriteLine($"START  {Path.GetFileName(root)} {length}");
            string original=PayloadSource(input,mib);
            var plan=NativeVolumes.PreviewCopy(input,output,original);
            string journal=plan.Workspace;
            Require(plan.EditBytes==portion && plan.ImageBytes==(long)mib<<20 && plan.UsesSparseStorage,
                "initial edit budget");
            string sha,seal;
            using(var session=Session.Image(input))
            {
                var request=Wire(new("open",Request:plan.Request('Q'))).Request!.Validate(true);
                var (_,_,volume)=request.SelectVolume(session,default);
                session.Read(volume);
                Require(session.CheckSpace().Consistent,"source allocation");
                var (pin,log,tree,image)=NativeVolumes.PrepareExisting(request,session,default);
                using(pin)
                using(log)
                using(image)
                {
                    var counters=new MountCounters();
                    var fs=new WorkspaceFileSystem(tree,123,counters,counters.Fail,pending:true,publish:image.Flush);
                    fs.Activate();
                    const string name=@"\data.bin";
                    long Room()=>tree.AdmissionSpace!.Value.RemainingBytes;
                    Require(fs.Create(name,0,Edit,0,[],0,out var n,out var h,out _,out _)==0,"new file");
                    Require(Room()==portion-4096 && fs.Flush(n,h,out _)==0 &&
                        image.State.Xid==2 && Room()==portion,"empty file checkpoint");
                    void Put(byte[] bytes,long offset,int expected=0)
                    {
                        var memory=GCHandle.Alloc(bytes,GCHandleType.Pinned);
                        try
                        {
                            int status=fs.Write(n,h,memory.AddrOfPinnedObject(),(ulong)offset,(uint)bytes.Length,
                                false,false,out uint written,out _);
                            Require(status==expected && written==(status==0?bytes.Length:0),
                                $"callback at {offset} returned {status:X8} for {written} bytes");
                        }
                        finally{memory.Free();}
                    }

                    Console.WriteLine("STEP  Seeded");
                    if(cumulative)
                    {
                        Require(fs.SetFileSize(n,h,(ulong)portion,false,out _)==0,"extend first half");
                        Put([87],0);
                        Put(Change[..2].ToArray(),portion-2);
                    }
                    else
                    {
                        var buffer=new byte[4*MiB];
                        for(int offset=0;offset<portion;offset+=buffer.Length)
                        {
                            Fill(buffer,offset,false);
                            Put(buffer,offset);
                            Require(Room()==portion-offset-buffer.Length,"decreasing budget");
                        }
                    }
                    long size=log.FileBytes,generation=log.Generation;
                    Put([9],portion,STATUS_DISK_FULL);
                    Require(fs.SetFileSize(n,h,(ulong)portion+1,false,out _)==STATUS_DISK_FULL &&
                        log.FileBytes==size && log.Generation==generation && Room()==0 && !File.Exists(output),
                        "a single extra byte cannot append a record");
                    Console.WriteLine($"STEP  Filled {size}");
                    Require(fs.Flush(n,h,out _)==0 && image.State.Xid==3 && Room()==portion-4096,
                        "publish full edit "+counters.LastError);
                    Console.WriteLine("STEP  Flushed");
                    if(cumulative)
                    {
                        void CheckFull()
                        {
                            long prior=log.FileBytes,revision=log.Generation;
                            Put([11],aggregate,STATUS_DISK_FULL);
                            Require(Room()==0 && fs.SetFileSize(n,h,(ulong)aggregate+1,false,out _)==STATUS_DISK_FULL &&
                                log.FileBytes==prior && log.Generation==revision,"replay limit before append");
                        }
                        Require(fs.SetFileSize(n,h,(ulong)aggregate,false,out _)==0,"extend second half");
                        CheckFull();
                        Require(fs.SetFileSize(n,h,(ulong)aggregate-65536,false,out _)==0 && Room()==65536,
                            "shrinking returns recovery space");
                        Require(fs.SetFileSize(n,h,(ulong)aggregate,false,out _)==0 && Room()==0,"use returned space");
                        Put([251],aggregate-1);
                        Put(Change[2..].ToArray(),portion);
                        Require(fs.Flush(n,h,out _)==0 && image.State.Xid==4,"flush both halves "+counters.LastError);
                        CheckFull();
                        Require(fs.Flush(n,h,out _)==0 && image.State.Xid==4 && Room()==0,"idle flush preserves limit");
                        Console.WriteLine($"STEP  Combined {Room()}");
                    }
                    else
                    {
                        Put(Change.ToArray(),Boundary-2);
                        Require(Room()==portion-2*WorkspaceData.Page,"cross-boundary edit");
                    }
                    fs.Cleanup(n,h,name,0);
                    fs.Close(n,h);
                    Require(fs.Drain() && image.State.Xid==4 && !File.Exists(output),"drain patched data");
                    sha=image.State.Sha256!;
                    seal=log.Fingerprint!;
                    image.Commit();
                }
            }

            Console.WriteLine("STEP  Released");
            CheckPayload(output,false,cumulative,portion);
            var result=NativeImages.SaveRevision(input,journal,replay,seal);
            Require(result.SourceSha256==original && result.WorkspaceSha256==seal &&
                result.DataBytes==length && result.Files==1 && result.Folders==0,"replay receipt");
            CheckPayload(replay,true,cumulative,portion);
            Require(CopyHash(input)==original && CopyHash(output)==sha && CopyHash(replay)==result.Sha256 &&
                CopyHash(journal)==seal,"reopened digests");
            if(cumulative)
                Require(Allocated(output)<48L*MiB && Allocated(replay)<48L*MiB,
                    "zero bands remain unallocated in both published files");
            using var process=Process.GetCurrentProcess();
            Console.WriteLine($"USAGE  {Allocated(output)} {Allocated(replay)} {process.PeakWorkingSet64}");
            Console.WriteLine($"PAYLOAD  {Path.GetFileName(root)} {original} {seal} {sha} {result.Sha256}");
        }
    }
}

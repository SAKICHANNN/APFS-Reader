using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;
using static Fsp.FileSystemBase;
using Durable=Apfs.Reader.Transactions.ExistingVolume.Editor.Durable;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingAdmissionTests()
    {
        MountRuntime.Prepare();
        int start=count;
        CheckWindowCharges();
        string root=ExistingScratch("admission-");
        foreach(bool fold in new[]{false,true})WorkspaceCalls.ExistingAdmission(root,fold);
        WorkspaceCalls.ExistingAttributeCases(root);
        Console.WriteLine($"PASS  {count-start} existing-volume admission checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void ExistingAdmission(string root,bool fold)
        {
            string prefix=Path.Combine(root,fold?"folded":"sensitive");
            string input=prefix+"-source.apfs",output=prefix+"-saved.apfs";
            var original=ExistingFixture(fold);
            WriteSeed(input,original);
            using(var session=new Durable(input,output))
            using(var lab=new Lab(session.Binding.Source.View,prefix+".apfswork",barrier:true,
                identity:session.Binding.Identity,imageAttributes:true))
            {
                session.Attach(lab.Tree,lab.File);
                lab.Barrier=session.Flush;
                long Remaining()=>lab.Tree.AdmissionSpace!.Value.RemainingBytes;
                void Deny(Func<int> operation,int refusal,string label)
                {
                    long before=lab.Tree.Generation,bytes=lab.File.Length,room=Remaining();
                    string? digest=lab.Log.Fingerprint;
                    int result=operation();
                    Require(result==refusal,label+" returned "+result.ToString("X8")+" "+lab.Counters.LastError);
                    Require(lab.Tree.Generation==before && lab.File.Length==bytes && lab.Log.Fingerprint==digest &&
                        lab.Stops==0 && !lab.Tree.Failed && Remaining()==room,"no side effects on "+label);
                }

                long free=Remaining();
                Require(free is >(2L<<20) and <(4L<<20) && lab.Fs.GetVolumeInfo(out var info)==0 &&
                    info.TotalSize==(ulong)original.Length && info.FreeSize==(ulong)free,
                    "space counts only reusable pages with headroom");
                const string compressed=@"\dir\compressed-lzfse-fork";
                Deny(()=>lab.Fs.Open(compressed,0,Edit,out _,out _,out _,out _),
                    STATUS_NOT_SUPPORTED,"protected write handle");
                var read=lab.Open(compressed,R);
                Require(lab.Bytes(read).Length==7873,"protected content remains readable");
                lab.Close(read);

                int Create(string name,uint attributes=0,ulong allocation=0)=>
                    lab.Fs.Create(name,0,Edit,attributes,[],allocation,out _,out _,out _,out _);
                Deny(()=>Create(@"\.private"),STATUS_NOT_SUPPORTED,"protected name");
                Deny(()=>Create(@"\offline",WorkspaceTree.Offline),STATUS_NOT_SUPPORTED,"unsupported attribute");
                Deny(()=>Create(@"\huge",allocation:(ulong)free),STATUS_DISK_FULL,"dense allocation with metadata");
                Require(lab.Tree.Find(@"\.private")==null && lab.Tree.Find(@"\offline")==null &&
                    lab.Tree.Find(@"\huge")==null,"no rejected name linked");
                var one=lab.Open(@"\hardlink");
                var other=lab.Open(@"\dir\file");
                Deny(()=>lab.Fs.CanDelete(one.Node,one.Desc,@"\hardlink"),STATUS_NOT_SUPPORTED,"linked removal");
                Deny(()=>lab.Fs.SetDelete(other.Node,other.Desc,@"\dir\file",true),
                    STATUS_NOT_SUPPORTED,"mark linked file");
                Deny(()=>lab.Fs.Rename(one.Node,one.Desc,@"\hardlink",@"\new",false),
                    STATUS_NOT_SUPPORTED,"linked rename");
                Deny(()=>lab.Fs.SetBasicInfo(one.Node,one.Desc,WorkspaceTree.Offline,0,0,0,0,out _),
                    STATUS_NOT_SUPPORTED,"metadata edit");
                Deny(()=>lab.Fs.SetBasicInfo(one.Node,one.Desc,uint.MaxValue,1,2,3,4,out _),
                    STATUS_NOT_SUPPORTED,"unrepresentable time");
                var empty=lab.Open(@"\empty");
                Deny(()=>lab.Put(empty,[1],(ulong)free),STATUS_DISK_FULL,"late sparse write");
                Deny(()=>lab.Fs.SetFileSize(empty.Node,empty.Desc,(ulong)free+4096,false,out _),
                    STATUS_DISK_FULL,"oversized grow");
                Require(lab.Bytes(empty).Length==0 && session.Transferred==0 && session.Generation==0,
                    "no rejected append or native write");

                byte[] bytes=ExistingBody(18,65537);
                Require(lab.Put(one,bytes)==0 && Remaining()==free-17*4096,"charge 17 pages once");
                long room=Remaining();
                Require(lab.Put(other,[43],5001)==0 && Remaining()==room,"shared window charged once");
                bytes[5001]=43;
                Require(lab.Bytes(one).SequenceEqual(bytes),"normal edit after refusals");
                var fresh=lab.New(@"\ordinary");
                Require(Remaining()==room-4096 && lab.Put(fresh,[1,2,3])==0 && Remaining()==room-8192,
                    "reserve new name and payload");
                Deny(()=>lab.Put(empty,[9],(ulong)Remaining()),STATUS_DISK_FULL,"combined pending data");
                Require(lab.Fs.Flush(null!,null!,out _)==0 && session.Xid==5 && lab.Stops==0,
                    "valid checkpoint after admission errors "+lab.Counters.LastError);
                var checkpoint=Remaining();
                Require(checkpoint<free && lab.Put(fresh,[4],2)==0 && Remaining()==checkpoint-4096,
                    "refresh admission at new checkpoint");
                // The first 64 KiB row is already committed. Cutting through
                // it at a 4 KiB boundary still appends a shorter journal row.
                const int kept=WorkspaceData.Page-4096;
                Require(lab.Fs.SetFileSize(one.Node,one.Desc,kept,false,out _)==0 &&
                    lab.Bytes(other).AsSpan().SequenceEqual(bytes.AsSpan(0,kept)),"shared truncated prefix");
                long cut=Remaining();
                Require(lab.Fs.GetVolumeInfo(out var shrunk)==0 && shrunk.FreeSize==(ulong)cut,
                    "reported space after truncation");
                Require(lab.Put(fresh,[4],2)==0 && Remaining()==cut,
                    $"repeat write changed available space after truncate from {cut} to {Remaining()}");
                Deny(()=>lab.Put(empty,[9],(ulong)cut),STATUS_DISK_FULL,"new tail charge");
                Require(lab.Fs.SetFileSize(other.Node,other.Desc,WorkspaceData.Page,false,out _)==0 &&
                    Remaining()==cut-4096 && lab.Bytes(one).AsSpan(kept).SequenceEqual(new byte[4096]),
                    "regrowth reserves one more page and clears the discarded suffix");

                Deny(()=>lab.Fs.Rename(fresh.Node,fresh.Desc,@"\ordinary",@"\hardlink",true),
                    STATUS_NOT_SUPPORTED,"protect replacement victim");
                Require(lab.Fs.Rename(fresh.Node,fresh.Desc,@"\ordinary",@"\final",false)==0,
                    "ordinary rename still works");
                lab.Close(one);lab.Close(other);lab.Close(empty);lab.Close(fresh);
                Require(lab.Fs.Drain() && lab.Stops==0 && session.Xid==6,"drain after refusals");
                var result=session.Commit();
                Require(result.Generation==lab.Log.Generation && result.VolumeId==session.Binding.Source.Volume.Uuid,
                    "published approved revision");
            }
            using var saved=new ImageSource(output);
            var view=ExistingVolume.BorrowFlat(saved,default);
            Require(view.Checkpoint.Xid==6 && Contents(view.View,"final") is [1,2,4] &&
                Contents(view.View,"hardlink").Length==WorkspaceData.Page &&
                Contents(view.View,"dir/file").AsSpan(WorkspaceData.Page-4096).SequenceEqual(new byte[4096]) &&
                Contents(view.View,"hardlink")[5001]==43 && Contents(view.View,"dir/file")[5001]==43 &&
                Contents(view.View,"empty").Length==0 && view.View.Find("new")==null,"only approved changes stored");
            Require(File.ReadAllBytes(input).SequenceEqual(original),"original unchanged");
        }
    }
}

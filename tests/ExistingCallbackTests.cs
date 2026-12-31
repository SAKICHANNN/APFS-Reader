using Apfs.Mount;
using Apfs.Reader.Transactions;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingCallbacks()
    {
        MountRuntime.Prepare();
        int start=count;
        string scratch=Path.GetFullPath(Path.Combine("artifacts","scratch"));
        Require((File.GetAttributes(scratch)&FileAttributes.ReparsePoint)==0,"ordinary scratch directory");
        string root=System.IO.Directory.CreateDirectory(Path.Combine(scratch,"existing-"+Guid.NewGuid().ToString("N"))).FullName;
        foreach(bool fold in new[]{false,true})
        {
            var image=ExistingFixture(fold);
            var source=new ExistingVolume(image);
            WorkspaceCalls.Existing(source,root);
            WorkspaceCalls.ReplayExisting(source,image,root);
        }
        WorkspaceCalls.JournalRanges(root);
        Console.WriteLine($"PASS  {count-start} existing image managed callback checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void Existing(ExistingVolume source,string folder)
        {
            string PathFor(string test)=>Path.Combine(folder,source.Names+"-"+test);
            Lab Fresh(string name)=>new(source.View,PathFor(name),barrier:true,identity:source.WorkspaceId());
            using(var lab=Fresh("writes"))
            {
                var editor=new ExistingVolume.Editor(source,lab.Tree);
                lab.Barrier=editor.Flush;
                var a=lab.Open(@"\hardlink");
                var b=lab.Open(@"\dir\file");
                var empty=lab.Open(@"\empty");
                var data=ExistingBody(9,8193);
                Require(lab.Put(a,data)==0 && lab.Put(b,[3,4,5],4095)==0 &&
                    lab.Put(empty,[6],4200)==0,"write aliases and grow empty file");
                new byte[]{3,4,5}.CopyTo(data,4095);
                Require(lab.Bytes(a).SequenceEqual(data) && lab.Bytes(b).SequenceEqual(data),"linked bytes before flush");
                int status=lab.Fs.Flush(a.Node,a.Desc,out _);
                Require(status==0 && editor.Xid==5 && editor.Generation==lab.Tree.Generation,
                    "checkpoint on file flush "+status.ToString("X8")+" "+lab.Counters.LastError);
                var checkpoint=editor.Snapshot();
                PublishedHistory(checkpoint,5,new(){{5,data}},["hardlink","dir/file"]);
                using(var file=new BufferSource(checkpoint))
                {
                    var grown=Contents(Open(file),"empty");
                    Require(grown.Length==4201 && grown[^1]==6 &&
                        !grown.AsSpan(0,4200).ContainsAnyExcept((byte)0),"gap before first write");
                }
                Require(lab.Fs.Flush(null!,null!,out _)==0 && editor.Xid==5 &&
                    editor.Snapshot().SequenceEqual(checkpoint),"no duplicate checkpoint on volume flush");
                Require(lab.Fs.SetFileSize(b.Node,b.Desc,2,false,out _)==0 &&
                    lab.Put(a,[7],end:true)==0,"truncate and append through different aliases");
                var final=new byte[]{data[0],data[1],7};
                lab.Close(a);
                lab.Close(b);
                lab.Close(empty);
                Require(lab.Fs.Drain() && editor.Xid==6 && lab.Stops==0,"publish on drain");
                PublishedHistory(editor.Snapshot(),6,new(){{5,data},{6,final}},["hardlink","dir/file"]);
            }
            using(var lab=new Lab(source.View,PathFor("wrong"),identity:new string('A',64)))
                Reject<InvalidDataException>(()=>new ExistingVolume.Editor(source,lab.Tree),"wrong journal source");
            using(var lab=Fresh("namespace"))
            {
                var editor=new ExistingVolume.Editor(source,lab.Tree);
                lab.Barrier=editor.Flush;
                void Commit(ulong xid)
                {
                    int status=lab.Fs.Flush(null!,null!,out _);
                    Require(status==0 && editor.Xid==xid && editor.Generation==lab.Tree.Generation,
                        "namespace commit "+xid+" "+status.ToString("X8")+" "+lab.Counters.LastError);
                }
                void Move(FileContext h,string to,bool replace=false)
                {
                    string from=((WorkspaceTree.Node)h.Node).Path;
                    Require(lab.Fs.Rename(h.Node,h.Desc,from,to,replace)==0,"rename "+from+" to "+to);
                }
                var a=lab.New(@"\A",options:Directory);
                var b=lab.New(@"\B",options:Directory);
                var child=lab.New(@"\A\Nested",options:Directory);
                var first=lab.New(@"\A\Nested\left");
                var second=lab.New(@"\A\Nested\right");
                Require(lab.Put(first,[1])==0 && lab.Put(second,[2,3])==0,"create and write before first flush");
                Commit(5);
                using var initial=new BufferSource(editor.Snapshot());
                var before=Open(initial);
                ulong left=before.Find("A/Nested/left")!.ObjectId,right=before.Find("A/Nested/right")!.ObjectId;
                Require(left!=right && left>=66 && right>=66,"native file numbers");
                Move(first,@"\A\Nested\swap");
                Move(second,@"\A\Nested\left");
                Move(first,@"\A\Nested\right");
                Move(child,@"\B\相册");
                var extra=lab.New(@"\B\相册\empty");
                lab.Close(a,CleanupDelete);
                Commit(6);
                using var swapped=new BufferSource(editor.Snapshot());
                var moved=Open(swapped);
                Require(moved.Find("A")==null && moved.Find("B/相册/empty")?.Length==0 &&
                    moved.Find("B/相册/left")?.ObjectId==right && moved.Find("B/相册/right")?.ObjectId==left &&
                    Contents(moved,"B/相册/left") is [2,3] && Contents(moved,"B/相册/right") is [1],
                    "swap, move, create and delete in one flush");
                var temp=lab.New(@"\B\tmp");
                var payload=ExistingBody(31,71003);
                Require(lab.Put(temp,payload)==0,"temporary payload");
                Move(temp,@"\B\相册\right",true);
                lab.Close(first,CleanupDelete);
                Commit(7);
                using var replacement=new BufferSource(editor.Snapshot());
                var saved=Open(replacement);
                Require(saved.Find("B/tmp")==null && saved.Find("B/相册/right")?.ObjectId>right &&
                    Contents(saved,"B/相册/right").SequenceEqual(payload),"temporary file replaced the old inode");
                lab.Close(extra,CleanupDelete);
                lab.Close(second,CleanupDelete);
                lab.Close(temp,CleanupDelete);
                lab.Close(child,CleanupDelete);
                lab.Close(b,CleanupDelete);
                Require(lab.Fs.Drain() && editor.Xid==8 && lab.Stops==0,"drain nested removals");
                var result=new ExistingVolume(editor.Snapshot());
                Require(result.View.Find("B")==null && result.Volume.FileCount==source.Volume.FileCount &&
                    result.NextFileId==73 && result.DataPages==source.DataPages,"clean namespace after drain");
            }
            using(var lab=Fresh("partial"))
            {
                var editor=new ExistingVolume.Editor(source,lab.Tree);
                lab.Barrier=editor.Flush;
                var file=lab.Open(@"\empty");
                var first=ExistingBody(17,600*4096);
                for(int i=0;i<first.Length;i+=65536)
                    Require(lab.Put(file,first[i..Math.Min(i+65536,first.Length)],(ulong)i)==0,"large write");
                Require(lab.Fs.Flush(null!,null!,out _)==0 && editor.Xid==5,"large checkpoint");
                var next=first.ToArray();
                next[850017]^=1;
                Require(lab.Put(file,[next[850017]],850017)==0 && lab.Fs.Flush(null!,null!,out _)==0 &&
                    editor.Xid==6 && lab.Stops==0,"one byte edit under space pressure "+lab.Counters.LastError);
                PublishedHistory(editor.Snapshot(),6,new(){{5,first},{6,next}},["empty"]);
                lab.Close(file);
            }
            using(var lab=Fresh("failure"))
            {
                var editor=new ExistingVolume.Editor(source,lab.Tree);
                var baseline=editor.Snapshot();
                lab.Barrier=editor.Flush;
                var h=lab.Open(@"\empty");
                Require(lab.Put(h,[1,2,3])==0,"staged workspace edit");
                Reject<OperationCanceledException>(()=>editor.Flush(false,new(true)),"canceled capture");
                lab.File.FailRead=true;
                Require(lab.Fs.Flush(null!,null!,out _)==STATUS_IO_DEVICE_ERROR &&
                    lab.Stops==1 && editor.Generation==0 && editor.Snapshot().SequenceEqual(baseline),
                    "failed journal readback cannot publish");
                lab.Close(h);
            }
        }
    }
}

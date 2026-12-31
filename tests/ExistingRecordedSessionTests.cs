using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;
using static Fsp.FileSystemBase;
using Editor=Apfs.Reader.Transactions.ExistingVolume.Editor;
using NativePublication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;
using Stage=Apfs.Reader.Transactions.PublicationStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class RecordedMedium(byte[] seed):Editor.IRecordedMedia
    {
        internal readonly ExistingStore File=new(seed);
        internal readonly List<(ulong Xid,ChangeMemory Record,ChangeMemory Pin)> Saved=[];
        internal Action<ChangeMemory,ChangeMemory>? OnBegin;
        internal int Size=seed.Length;
        internal readonly List<ChangeMemory> Plans=[];
        internal readonly List<string> Anchors=[];
        internal Action<ChangeMemory>? OnPlan;
        internal Action? OnAnchor;
        public void Anchor(ulong xid,string digest)
        {
            Require(Saved.Last().Xid==xid && Plans.Last().ReadBack && RecordHash(Plans.Last().Bytes)==digest &&
                Saved.Last().Record.ReadBack && Saved.Last().Pin.ReadBack && Anchors.Count==Saved.Count-1 &&
                File.Flushes.Count==Anchors.Count*7,"persisted intent before any new image flush");
            OnAnchor?.Invoke();
            Anchors.Add(digest);
        }
        public long Length=>Size;
        public int Read(Stage stage,long at,Span<byte> bytes)=>File.Read(stage,at,bytes);
        public int Write(Stage stage,long at,ReadOnlySpan<byte> bytes)=>File.Write(stage,at,bytes);
        public void Flush(Stage stage)=>File.Flush(stage);
        public (NativePublication.IChangeStore,NativePublication.IChangeStore,NativePublication.IChangeStore) Begin(ulong xid)
        {
            var log=new ChangeMemory("record",[]);
            var pin=new ChangeMemory("pin",[]);
            Saved.Add((xid,log,pin));
            OnBegin?.Invoke(log,pin);
            var plan=new ChangeMemory("intent",[]);
            Plans.Add(plan);
            OnPlan?.Invoke(plan);
            return (log,pin,plan);
        }
    }

    sealed class ClosedMedium(RecordedMedium medium,InputPath folder):Editor.IRecordedInput
    {
        static int Index(ulong xid)=>checked((int)xid-3);
        public byte[] Intent(ulong xid)=>medium.Plans[Index(xid)].Bytes;
        public byte[] Pin(ulong xid)=>medium.Saved[Index(xid)].Pin.Bytes;
        public byte[] Record(ulong xid,int pages)=>medium.Saved[Index(xid)].Record.Bytes;
        public WorkspaceLog OpenJournal(string identity,CancellationToken cancel)
        {
            var input=new FileStream(folder.OpenFile("bound.apfswork",exact:true)!,FileAccess.Read,1);
            try{return new WorkspaceLog(input,identity,false,cancel);}
            catch{input.Dispose();throw;}
        }
    }

    public static void ExistingRecordedSession()
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline recorded session");
        MountRuntime.Prepare();
        int start=count;
        using var folder=new InputPath(ExistingScratch("recorded-session-"));
        WorkspaceCalls.RecordedSession(folder.Folder);
        Console.WriteLine($"PASS  {count-start} recorded callback checks");
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void RecordedSession(string root)
        {
            const string name=@"\holes.bin";
            var seed=HoleSource();
            var source=new ExistingVolume(seed);
            string identity=source.WorkspaceId();
            Lab Start(string key)=>new(source.View,Path.Combine(root,key+".apfswork"),
                barrier:true,identity:identity,imageAttributes:true);
            using(var lab=Start("changes"))
            {
                var media=new RecordedMedium(seed);
                var session=new Editor.Recorded(source,lab.Tree,lab.File,media);
                lab.Barrier=session.Flush;
                Reject<InvalidDataException>(()=>session.Receipts(),"no premature release");
                var file=lab.Open(name);
                var seals=new List<(long Generation,string Digest,string Image)>();
                string previous=RecordHash(seed);
                void Commit(ulong xid,bool final=false)
                {
                    var disk=media.File;
                    Require(final?lab.Fs.Drain():lab.Fs.Flush(null!,null!,out _)==0,
                        "recorded file flush "+lab.Counters.LastError);
                    Require(session.Generation==lab.Log.Generation && session.Xid==xid &&
                        media.Saved.Count==(int)xid-2 && media.Saved[^1].Xid==xid && disk.Flushes.Count==media.Saved.Count*7,
                        "one recorded change and seven flushes");
                    var model=new ExistingVolume(disk.Bytes);
                    Require(model.Checkpoint.Xid==xid && model.PreviousXid==xid-1 &&
                        disk.Writes[^1]==(Stage.Clean,0),"clean checked native checkpoint at return");
                    var (_,log,pin)=media.Saved.Last();
                    var views=NativePublication.Recover(disk.Bytes,log.Bytes,Convert.ToHexString(pin.Bytes));
                    Require(views.AtRevised && !views.AtOriginal && views.Original.Digest==previous &&
                        views.Revised.Digest==model.Digest,"every callback recoverable");
                    previous=model.Digest;
                    seals.Add((lab.Log.Generation,lab.Log.Fingerprint!,previous));
                    if(final)return;
                    int writes=disk.Writes.Count,barriers=disk.Flushes.Count;
                    Require(lab.Fs.Flush(null!,null!,out _)==0 && session.Xid==xid && disk.Writes.Count==writes &&
                        disk.Flushes.Count==barriers && media.Saved.Count==seals.Count,"no duplicate on empty flush");
                }

                Require(lab.Put(file,[41,42,43],65535)==0,"cross the sparse window boundary");
                Commit(3);
                Require(lab.Fs.SetFileSize(file.Node,file.Desc,65537,false,out _)==0 &&
                    lab.Fs.Rename(file.Node,file.Desc,name,@"\a.bin",false)==0,"truncate and rename");
                Commit(4);
                var draft=lab.New(@"\draft.bin");
                Require(lab.Put(draft,ExistingBody(5,8193))==0,"create and populate");
                Commit(5);
                Require(lab.Fs.CanDelete(file.Node,file.Desc,@"\a.bin")==0,"allow unlink");
                lab.Close(file,CleanupDelete);
                Commit(6);
                byte[] expected=ExistingBody(5,8193);
                for(int i=7;i<=18;i++)
                {
                    int offset=(i*4095)%expected.Length;
                    expected[offset]=(byte)(i+11);
                    Require(lab.Put(draft,[expected[offset]],(ulong)offset)==0,"single-byte edit");
                    if(i==18)lab.Close(draft);
                    Commit((ulong)i,i==18);
                }
                var receipts=session.Receipts();
                string anchor=media.Anchors.Last();
                byte[] Load(ulong xid)=>media.Plans[(int)xid-3].Bytes;
                var intents=Editor.RecordedIntent.Read(18,16,anchor,Load);
                Require(intents.Select(p=>p.Expected).SequenceEqual(receipts),"anchored intended steps");
                Reject<InvalidDataException>(()=>Editor.RecordedIntent.Read(18,15,anchor,Load),"untrusted suffix");
                Reject<InvalidDataException>(()=>Editor.RecordedIntent.Read(18,16,media.Anchors[0],Load),"older anchor");
                Reject<InvalidDataException>(()=>Editor.RecordedIntent.Read(18,16,anchor,
                    xid=>Load(xid==6?7:xid)),"substituted intermediate step");
                Reject<InvalidDataException>(()=>Editor.RecordedIntent.Read(18,16,anchor,
                    xid=>Load(xid)[..^1]),"short intent");
                foreach(int offset in new[]{0,8,16,24,32,36,40,72,104,136,168,200,255})
                {
                    byte[] damaged=Load(18).ToArray();
                    damaged[offset]^=1;
                    Reject<InvalidDataException>(()=>Editor.RecordedIntent.Read(18,16,anchor,
                        xid=>xid==18?damaged:Load(xid)),"changed intent");
                    if(offset is 0 or 8 or 36 or 40 or 168 or 200 or 255)
                        Reject<InvalidDataException>(()=>Editor.RecordedIntent.Read(18,16,RecordHash(damaged),
                            xid=>xid==18?damaged:Load(xid)),"inconsistent freshly hashed intent");
                }
                Reject<OperationCanceledException>(()=>Editor.RecordedIntent.Read(18,16,anchor,Load,new(true)),
                    "cancel intent verification");
                var result=new ExistingVolume(media.File.Bytes);
                Require(receipts.Length==16 && lab.Stops==0 && result.View.Find("a.bin")==null &&
                    Contents(result.View,"draft.bin").SequenceEqual(expected),"final recorded namespace");
                byte[] observed=media.File.Bytes;
                for(int i=receipts.Length-1;i>=0;i--)
                {
                    var receipt=receipts[i];
                    var (xid,record,pin)=media.Saved[i];
                    Require(receipt.Xid==xid && receipt.Transfer.RecordSha256==Convert.ToHexString(pin.Bytes) &&
                        (receipt.Generation,receipt.JournalSha256,receipt.Transfer.ImageSha256)==seals[i] &&
                        receipt.Transfer.ImageSha256==RecordHash(observed),"bound flush receipt");
                    var restored=NativePublication.Recover(observed,record.Bytes,receipt.Transfer.RecordSha256);
                    observed=RecordImage(restored.Original);
                    Require(RecordHash(observed)==receipt.OpeningSha256,"previous generation matches");
                }
                Require(observed.SequenceEqual(seed),"original recovered after repeated ring reuse");
                Reject<InvalidDataException>(()=>session.Flush(false),"terminal drain");
            }

            var medium=new RecordedMedium(seed);
            using(var lab=Start("bound"))
            {
                var session=new Editor.Recorded(source,lab.Tree,lab.File,medium);
                lab.Barrier=session.Flush;
                var item=lab.New(@"\bound.bin");
                for(int i=0;i<128;i++)
                    Require(lab.Put(item,[(byte)i])==0 && lab.Fs.Flush(null!,null!,out _)==0 &&
                        medium.Saved.Count==i+1,"recorded window "+i+" "+lab.Counters.LastError);
                long length=lab.Log.FileBytes,generation=lab.Log.Generation;
                int writes=medium.File.Writes.Count;
                Require(lab.Put(item,[255])==STATUS_DISK_FULL &&
                    lab.Fs.SetFileSize(item.Node,item.Desc,77,false,out _)==STATUS_DISK_FULL &&
                    lab.Fs.Rename(item.Node,item.Desc,@"\bound.bin",@"\full.bin",false)==STATUS_DISK_FULL &&
                    lab.Log.FileBytes==length && lab.Log.Generation==generation && medium.File.Writes.Count==writes &&
                    lab.Bytes(item) is [127],"refuse work beyond the last recoverable step before journal append");
                lab.Close(item);
                Require(lab.Fs.Drain() && lab.Stops==0 && session.Receipts().Length==128 &&
                    medium.Anchors.Count==128 && medium.File.Writes.Count==writes,"drain the full recorded session");
                var steps=Editor.RecordedIntent.Read(130,128,medium.Anchors[^1],id=>medium.Plans[(int)id-3].Bytes);
                Require(steps.Select(s=>s.Expected).SequenceEqual(session.Receipts()) &&
                    Contents(new ExistingVolume(medium.File.Bytes).View,"bound.bin") is [127],"exact final checkpoint");
            }
            using(var folder=new InputPath(root))
            {
                var replay=Editor.VerifyRecorded(medium.File.Bytes,130,128,medium.Anchors[^1],new ClosedMedium(medium,folder));
                Require(replay.Images.Transactions==128 && replay.Images.Latest.AtRevised &&
                    RecordImage(replay.Images.First).SequenceEqual(seed) &&
                    RecordImage(replay.Images.Latest.Revised).SequenceEqual(medium.File.Bytes),
                    "full history recovers and replays after the limit");
                Console.WriteLine("BOUND  128 verified checkpoints, refused write, resize and rename, replayed all steps");
            }
            int failures=0;
            foreach(string fault in new[]{"pin","record","tail","old","pin-read","lost","size","media","short",
                "journal","nested","cut","cancel","marker","begin","anchor","post","mid","readback","confirm"})
            {
                using var lab=Start(fault);
                var media=new RecordedMedium(seed);
                var session=new Editor.Recorded(source,lab.Tree,lab.File,media);
                lab.Barrier=session.Flush;
                var h=lab.Open(name);
                for(int i=0;i<2;i++)
                    Require(lab.Put(h,[(byte)(i+1)],200)==0 && lab.Fs.Flush(null!,null!,out _)==0,
                        "opening changes before "+fault);
                var file=media.File;
                int writes=file.Writes.Count;
                var (_,record,pin)=media.Saved.Last();
                var previous=file.Bytes.ToArray();
                if(fault is "lost" or "nested" or "cut" or "short" or "journal" or "pin" or "size" or
                    "begin" or "anchor" or "post" or "mid" or "readback" or "confirm")
                    Require(lab.Put(h,[55],100)==0,"pending third transaction");
                switch(fault)
                {
                    case "pin":pin.Bytes[0]^=1;break;
                    case "record":record.Bytes[^1]^=1;break;
                    case "lost":media.OnBegin=(_,_)=>record.Bytes[12]^=1;break;
                    case "pin-read":record.OnRead=n=>{pin.Bytes[0]^=1;record.OnRead=null;return n;};break;
                    case "tail":record.Bytes=[..record.Bytes,0];break;
                    case "old":media.Saved[0].Record.Bytes[^1]^=1;break;
                    case "size":media.Size--;break;
                    case "marker":media.Plans[^1].Bytes[168]^=1;break;
                    case "begin":media.OnPlan=item=>item.OnAppend=n=>n-1;break;
                    case "anchor":media.OnAnchor=()=>throw new IOException();break;
                    case "post":media.OnAnchor=()=>media.Plans[^1].Bytes[8]^=1;break;
                    case "confirm":media.OnAnchor=()=>media.Saved[^1].Pin.Bytes[5]^=1;break;
                    case "readback":media.OnPlan=item=>item.OnRead=n=>-n;break;
                    case "mid":file.OnFlush=_=>media.Plans[^1].Bytes[168]^=1;break;
                    case "media":file.Bytes[^1]^=1;break;
                    case "short":media.OnBegin=(r,_)=>r.OnAppend=n=>n-1;break;
                    case "journal":lab.File.FailRead=true;break;
                    case "nested":media.OnBegin=(_,_)=>Reject<InvalidDataException>(()=>session.Flush(false),"nested");break;
                    case "cut":file.OnFlush=s=>{if(s==Stage.Checkpoint)throw new IOException();};break;
                }
                if(fault=="cancel")
                    Reject<OperationCanceledException>(()=>session.Flush(false,new(true)),"cancel session");
                else if(fault=="old")
                {
                    lab.Close(h);
                    Reject<IOException>(()=>lab.Fs.Drain(),"older history checked on drain");
                    Require(lab.Stops==1,"failed release stops the workspace");
                }
                else
                    Require(lab.Fs.Flush(null!,null!,out _)==STATUS_IO_DEVICE_ERROR &&
                        lab.Stops==1,"failed callback stops "+fault+" "+lab.Counters.LastError);
                Reject<InvalidDataException>(()=>session.Receipts(),"no false final receipt");
                Reject<InvalidDataException>(()=>session.Flush(false),"no retry after "+fault);
                if(fault=="cut")
                {
                    var last=media.Saved.Last();
                    var pair=NativePublication.Recover(file.Bytes,last.Record.Bytes,Convert.ToHexString(last.Pin.Bytes));
                    Require(file.Writes.Count>writes && file.Writes.Last().Stage==Stage.Checkpoint &&
                        RecordImage(pair.Original).SequenceEqual(previous) && !pair.AtRevised &&
                        pair.Revised.Checkpoint.Xid==5,"interrupted next edit");
                }
                else if(fault=="mid")
                    Require(file.Writes.Count>writes && file.Writes.Last().Stage==Stage.Retired &&
                        file.Flushes.Last()==Stage.Retired,"intent loss stops at the first flush");
                else Require(file.Writes.Count==writes,"no extra page writes after "+fault);
                if(fault!="old")lab.Close(h);
                failures++;
            }
            Console.WriteLine($"RECORDEDSESSION  16 checkpoints recovered in reverse, {failures} stopped sessions");
        }
    }
}

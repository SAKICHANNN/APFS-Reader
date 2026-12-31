using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using Apfs.Reader.Transactions;
using Microsoft.Win32.SafeHandles;
using static Fsp.FileSystemBase;
using Editor=Apfs.Reader.Transactions.ExistingVolume.Editor;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;
using Stage=Apfs.Reader.Transactions.PublicationStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingRecordedChain()
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline recorded chain");
        MountRuntime.Prepare();
        int start=count;
        CycleCases.RecordedChain();
        Console.WriteLine($"PASS  {count-start} recorded chain checks");
    }

    static partial class CycleCases
    {
        sealed class ChainFile:Editor.IRecordedMedia,IDisposable
        {
            readonly InputPath folder;
            readonly SafeFileHandle live;
            readonly List<SafeFileHandle> retained=[];
            internal int Writes,Headers,Barriers;
            internal string? AnchorHash;
            internal string? ExitAt;
            bool interrupt;
            public void Anchor(ulong xid,string digest)
            {
                Require(xid==(ulong)Headers+3 && Barriers==Headers*7,"independent anchor before changing bytes");
                AnchorHash=digest;
                if(xid==10 && ExitAt!=null)
                {
                    Console.WriteLine($"CHAINEXIT  {ExitAt} {Path.GetFileName(folder.Folder)} {digest}");
                    Console.Out.Flush();
                    interrupt=true;
                }
            }
            public long Length=>RandomAccess.GetLength(live);

            internal ChainFile(InputPath folder,byte[] seed)
            {
                this.folder=folder;
                live=CreateRecorded(folder,"live.apfs");
                try
                {
                    RandomAccess.Write(live,seed,0);
                    RandomAccess.FlushToDisk(live);
                }
                catch{live.Dispose();throw;}
            }

            public int Read(Stage stage,long at,Span<byte> bytes)=>RandomAccess.Read(live,bytes,at);
            public int Write(Stage stage,long at,ReadOnlySpan<byte> bytes)
            {
                Require(Length==4*MiB && at>=0 && at<=Length-bytes.Length && at%Bs==0 && bytes.Length%Bs==0 &&
                    (stage==Stage.Clean)==(at==0),"bounded live write");
                if(interrupt)
                {
                    if(ExitAt=="Ready")Environment.Exit(73);
                    if((stage==Stage.Payload && ExitAt=="PayloadSector") ||
                        (stage==Stage.Clean && ExitAt=="PrimarySector"))
                    {
                        RandomAccess.Write(live,bytes[..512],at);
                        RandomAccess.FlushToDisk(live);
                        Environment.Exit(73);
                    }
                }
                RandomAccess.Write(live,bytes,at);
                Writes+=bytes.Length/Bs;
                if(at==0)Headers++;
                return bytes.Length;
            }
            public void Flush(Stage stage)
            {
                Require((int)stage==Barriers%7+1,"ordered native file flush");
                RandomAccess.FlushToDisk(live);
                Barriers++;
                if(interrupt && ExitAt==stage.ToString())Environment.Exit(73);
            }
            public (Publication.IChangeStore,Publication.IChangeStore,Publication.IChangeStore) Begin(ulong xid)
            {
                Require(xid==(ulong)Headers+3 && Headers<8,"next recorded file version");
                if(xid==10 && ExitAt=="BeforeIntent")
                {
                    // The journal already holds the new workspace commit.
                    // No tenth native record or intent has been created.
                    Require(AnchorHash!=null && Headers==7,"previous complete intent");
                    Console.WriteLine($"CHAINEXIT  {ExitAt} {Path.GetFileName(folder.Folder)} {AnchorHash}");
                    Console.Out.Flush();
                    Environment.Exit(73);
                }
                FileChangeStore Add(string suffix)
                {
                    var handle=CreateRecorded(folder,xid+suffix);
                    retained.Add(handle);
                    return new(handle);
                }
                return (Add(".changes"),Add(".pin"),Add(".intent"));
            }
            public void Dispose()
            {
                foreach(var file in retained)file.Dispose();
                live.Dispose();
            }
        }

        internal static void RecordedChain()
        {
            using var folder=RecordedDirectory();
            var seed=HoleSource();
            Editor.RecordedStep[] steps;
            string anchor;
            using(var file=new ChainFile(folder,seed))
            {
                steps=WorkspaceCalls.ChainEdits(new ExistingVolume(seed),file,folder.Folder);
                anchor=file.AnchorHash??throw new InvalidDataException("Missing saved intent.");
                Require(steps.Length==8 && file.Headers==8 && file.Barriers==56 &&
                    file.Writes==steps.Sum(s=>s.Transfer.Pages),"all transfers went to one generated image");
            }
            var intents=Editor.RecordedIntent.Read(10,8,anchor,
                xid=>ReadRecorded(folder,xid+".intent",Editor.RecordedIntent.Size));
            Require(intents.Select(i=>i.Expected).SequenceEqual(steps),"every intent matched its transfer");
            var data=ReadRecorded(folder,"live.apfs",seed.Length);
            byte[] journal=ReadRecorded(folder,"changes.apfswork",checked((int)steps[^1].JournalBytes));
            string first=RecordHash(seed);
            string last=steps[^1].Transfer.ImageSha256;
            Require(RecordHash(data)==last,"closed image matches the last receipt");
            var pins=new string[steps.Length];
            for(int i=0;i<pins.Length;i++)
            {
                var step=steps[i];
                pins[i]=Convert.ToHexString(ReadRecorded(folder,step.Xid+".pin",32));
                Require(step.Xid==(ulong)i+3 && pins[i]==step.Transfer.RecordSha256 &&
                    step.OpeningSha256==(i==0?first:steps[i-1].Transfer.ImageSha256) &&
                    RecordHash(journal.AsSpan(0,(int)step.JournalBytes))==step.JournalSha256,
                    "closed journal prefix and independent transfer digest");
            }
            byte[] Load(int index)
            {
                var step=steps[index];
                return ReadRecorded(folder,step.Xid+".changes",Bs+step.Transfer.Pages*(8+2*Bs));
            }
            var recovered=Publication.RecoverHistory(data,first,last,pins,Load);
            Require(recovered.Latest.AtRevised && RecordImage(recovered.First).SequenceEqual(seed) &&
                RecordImage(recovered.Latest.Revised).SequenceEqual(data),"recover from closed files");
            using(var input=new FileStream(folder.OpenFile("changes.apfswork",exact:true)!,FileAccess.Read,1))
            using(var log=new WorkspaceLog(input,recovered.First.WorkspaceId(),false))
            {
                ExistingVolume Forward(Editor.RecordedStep[] receipts,CancellationToken cancel=default)
                    =>Editor.ReplayRecorded(recovered.First,log,receipts,cancel);
                Reject<OperationCanceledException>(()=>Forward(steps,new(true)),"cancel forward replay");
                Reject<InvalidDataException>(()=>Forward(steps[1..]),"missing opening step");
                Reject<InvalidDataException>(()=>Forward(steps[..^1]),"unaccounted journal tail");
                Reject<InvalidDataException>(()=>Forward([..steps[..3],..steps[4..]]),"missing intermediate step");
                void Change(Editor.RecordedStep other,string reason)
                {
                    var copy=steps.ToArray();
                    copy[1]=other;
                    Reject<InvalidDataException>(()=>Forward(copy),reason);
                }
                var second=steps[1];
                Change(second with{Generation=second.Generation-1},"another valid journal generation");
                Change(second with{JournalBytes=second.JournalBytes-4096},"wrong journal length");
                Change(second with{JournalSha256=steps[0].JournalSha256},"unbound earlier digest");
                Change(second with{OpeningSha256=first},"wrong opening bytes");
                Change(second with{Transfer=second.Transfer with{RecordSha256=steps[0].Transfer.RecordSha256}},
                    "another valid page record");
                Change(second with{Transfer=second.Transfer with{Pages=second.Transfer.Pages-1}},"short transfer");
                var forged=steps.ToArray();
                forged[^1]=steps[^1] with{Transfer=steps[^1].Transfer with{ImageSha256=first}};
                Reject<InvalidDataException>(()=>Forward(forged),"wrong last image digest");
                var rebuilt=Forward(steps);
                Require(rebuilt.JournalPages==0 && RecordImage(rebuilt).SequenceEqual(data) &&
                    !log.FailureObserved,"journal alone regenerates every recorded checkpoint");
            }
            ChangedChain(folder,data,anchor);
            Console.WriteLine($"CHAIN  {Path.GetFileName(folder.Folder)} {first} {last} {anchor}");
            foreach(var step in steps)
                Console.WriteLine($"STEP  {step.Xid} {step.Generation} {step.JournalBytes} {step.JournalSha256} "+
                    $"{step.Transfer.Pages} {step.Transfer.RecordSha256} {step.Transfer.ImageSha256}");
        }
    }

    static partial class WorkspaceCalls
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static Editor.RecordedStep[] ChainEdits(ExistingVolume source,Editor.IRecordedMedia file,string root)
        {
            using var lab=new Lab(source.View,Path.Combine(root,"changes.apfswork"),barrier:true,
                identity:source.WorkspaceId(),imageAttributes:true);
            var writer=new Editor.Recorded(source,lab.Tree,lab.File,file);
            lab.Barrier=writer.Flush;
            void Commit(ulong xid)
            {
                Require(lab.Fs.Flush(null!,null!,out _)==0 && writer.Xid==xid &&
                    writer.Generation==lab.Log.Generation,"recorded checkpoint "+xid+" "+lab.Counters.LastError);
            }

            const string old=@"\holes.bin",work=@"\work.bin",temp=@"\draft.bin",final=@"\result.bin";
            var item=lab.Open(old);
            Require(lab.Put(item,[41,42,43],65535)==0,"cross a workspace boundary");
            Commit(3);
            Require(lab.Fs.SetFileSize(item.Node,item.Desc,65537,false,out _)==0 &&
                lab.Fs.Rename(item.Node,item.Desc,old,work,false)==0,"truncate then rename");
            lab.Close(item);
            Commit(4);
            var draft=lab.New(temp);
            Require(lab.Put(draft,ExistingBody(5,8193))==0,"create a populated draft");
            Commit(5);
            Require(lab.Fs.Rename(draft.Node,draft.Desc,temp,work,true)==0,"replace through rename");
            Commit(6);
            Require(lab.Put(draft,[161,178,195],end:true)==0,"append after replacement");
            Commit(7);
            Require(lab.Fs.CanDelete(draft.Node,draft.Desc,work)==0,"check removal");
            lab.Close(draft,CleanupDelete);
            Commit(8);
            var result=lab.New(final);
            Require(lab.Put(result,ExistingBody(9,8205))==0,"new stream after removal");
            Commit(9);
            Require(lab.Put(result,[55,66],4095)==0,"edit across native page boundary");
            lab.Close(result);
            Require(lab.Fs.Drain() && writer.Xid==10 && lab.Stops==0,"final recorded drain");
            return writer.Receipts();
        }
    }
}

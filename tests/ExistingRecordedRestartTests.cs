using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;
using Editor=Apfs.Reader.Transactions.ExistingVolume.Editor;
using NativePublication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingChainExit(string stop)
    {
        Require(DriverLabLocation.Allowed(Environment.CurrentDirectory,dedicated:true),"offline chain exit");
        MountRuntime.Prepare();
        CycleCases.ChainExit(stop);
    }

    public static void ExistingChainRead(bool review)=>CycleCases.ChainRead(review);

    static partial class CycleCases
    {
        internal static void ChainExit(string stop)
        {
            using var folder=RecordedDirectory();
            byte[] seed=HoleSource();
            using var file=new ChainFile(folder,seed){ExitAt=stop};
            WorkspaceCalls.ChainEdits(new ExistingVolume(seed),file,folder.Folder);
            throw new InvalidOperationException("Expected process exit inside a native callback.");
        }

        sealed class ReadChain(InputPath folder):Editor.IRecordedInput
        {
            internal Action<string,ulong,byte[]>? Observe;
            byte[] Read(ulong xid,string suffix,int length)
            {
                Require(xid is >=3 and <=10,"fixed transaction range");
                byte[] bytes=ReadRecorded(folder,xid+suffix,length);
                Observe?.Invoke(suffix,xid,bytes);
                return bytes;
            }
            public byte[] Intent(ulong xid)=>Read(xid,".intent",Editor.RecordedIntent.Size);
            public byte[] Pin(ulong xid)=>Read(xid,".pin",32);
            public byte[] Record(ulong xid,int pages)=>Read(xid,".changes",checked(Bs+pages*(8+2*Bs)));
            public WorkspaceLog OpenJournal(string identity,CancellationToken cancel)
            {
                var file=new FileStream(folder.OpenFile("changes.apfswork",exact:true)!,FileAccess.Read,1);
                try
                {
                    Require(file.Length is >0 and <=4*MiB,"small chain workspace");
                    return new WorkspaceLog(file,identity,false,cancel);
                }
                catch{file.Dispose();throw;}
            }
        }

        internal static void ChainRead(bool review)
        {
            string project=Environment.CurrentDirectory;
            Require(DriverLabLocation.Allowed(project,dedicated:true),"offline chain reader");
            using var input=Console.OpenStandardInput();
            Span<byte> request=stackalloc byte[review?80:48];
            input.ReadExactly(request);
            Require(input.ReadByte()==-1,"fixed chain request");
            string name="recorded-"+new Guid(request[..16]).ToString("N");
            string anchor=Convert.ToHexString(request[16..48]);
            using var folder=new InputPath(Path.Combine(project,"artifacts","scratch",name));
            var observed=ReadRecorded(folder,"live.apfs",4*MiB);
            if(review)
            {
                var later=Editor.ReviewLaterJournal(observed,9,7,anchor,new ReadChain(folder),
                    Convert.ToHexString(request[48..]));
                Require(later.FreshnessUnknown && later.Native.Images.Latest.AtRevised &&
                    later.Candidate.Checkpoint.Xid==10 && later.Generation==11 &&
                    ReadRecorded(folder,"live.apfs",4*MiB).SequenceEqual(observed),"separate candidate only");
                // The parent independently checks the generated 4 MiB view
                // directly from the pipe. No output image is created here.
                byte[] bytes=RecordImage(later.Candidate);
                using var stream=Console.OpenStandardOutput();
                stream.Write(bytes);
                stream.Flush();
                return;
            }
            var verified=Editor.VerifyRecorded(observed,10,8,anchor,new ReadChain(folder));
            var evidence=verified.Images;
            Require(ReadRecorded(folder,"live.apfs",4*MiB).SequenceEqual(observed),"unchanged observation");
            Console.WriteLine($"RESTART  {name} {evidence.First.Digest} {evidence.Latest.Revised.Digest} "+
                $"{anchor} {RecordHash(observed)} {evidence.Latest.AtOriginal} {evidence.Latest.AtRevised}");
            foreach(var intent in verified.Intents)
            {
                var step=intent.Expected;
                Console.WriteLine($"PLAN  {step.Xid} {step.Generation} {step.JournalBytes} {step.JournalSha256} "+
                    $"{step.Transfer.Pages} {step.Transfer.RecordSha256} {step.Transfer.ImageSha256}");
            }
        }

        static void ChangedChain(InputPath folder,byte[] observed,string anchor)
        {
            foreach(string part in new[]{".intent",".pin",".changes","observation"})
            {
                var copy=observed.ToArray();
                var reader=new ReadChain(folder);
                int calls=0;
                reader.Observe=(suffix,xid,data)=>
                {
                    if(part=="observation")
                    {
                        if(calls++==0)copy[^1]^=1;
                    }
                    else if(suffix==part && xid==5 && ++calls==2)data[^1]^=1;
                };
                Reject<InvalidDataException>(()=>Editor.VerifyRecorded(copy,10,8,anchor,reader),
                    "evidence changed during recovery "+part);
                Require(calls>=2,"reached second pass "+part);
            }
            var fresh=new ReadChain(folder);
            Reject<OperationCanceledException>(()=>Editor.VerifyRecorded(observed,10,8,anchor,fresh,new(true)),
                "canceled recovery");
            var valid=Editor.VerifyRecorded(observed,10,8,anchor,fresh);
            Require(valid.Images.Latest.AtRevised && !valid.Images.Latest.AtOriginal &&
                valid.Images.Transactions==8 && valid.Intents.Length==8,"complete chain validated with one anchor");
            var steps=valid.Intents.Select(intent=>intent.Expected).ToArray();
            string journal=steps[^1].JournalSha256;
            string prior=valid.Intents[^2].Sha256;
            byte[] before=RecordImage(valid.Images.Latest.Original);
            Reject<InvalidDataException>(()=>Editor.VerifyRecorded(before,9,7,prior,fresh),
                "strict verification rejects an unwitnessed journal tail");
            Reject<InvalidDataException>(()=>Editor.ReviewLaterJournal(observed,10,8,anchor,fresh,journal),
                "no later workspace");
            Reject<InvalidDataException>(()=>Editor.ReviewLaterJournal(before,9,7,prior,fresh,steps[^2].JournalSha256),
                "wrong full workspace hash");
            var priorPair=NativePublication.Recover(before,fresh.Record(9,steps[^2].Transfer.Pages),
                steps[^2].Transfer.RecordSha256);
            var incomplete=RecordImage(priorPair.Original);
            Reject<InvalidDataException>(()=>Editor.ReviewLaterJournal(incomplete,9,7,prior,fresh,journal),
                "latest native checkpoint is missing");
            Reject<OperationCanceledException>(()=>Editor.ReviewLaterJournal(before,9,7,prior,fresh,journal,new(true)),
                "cancel later review");
            var review=Editor.ReviewLaterJournal(before,9,7,prior,fresh,journal);
            Require(review.FreshnessUnknown && review.Generation==steps[^1].Generation &&
                review.Bytes==steps[^1].JournalBytes && review.Sha256==journal &&
                review.Native.Images.Latest.AtRevised && review.Native.Images.Transactions==7 &&
                review.Native.Images.Latest.Revised.Checkpoint.Xid==9 &&
                RecordImage(review.Native.Images.Latest.Revised).SequenceEqual(before) &&
                RecordImage(review.Candidate).SequenceEqual(observed) && review.Candidate.JournalPages==0,
                "separate later journal reproduces the withheld native edit");
        }
    }
}

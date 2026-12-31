using Apfs.Mount;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Editor
    {
        // Owner keeps the observation and all evidence read-only and stable.
        // The workspace log is opened exclusively for this check and owned
        // by the verifier. There is no write or promotion operation.
        internal interface IRecordedInput
        {
            byte[] Intent(ulong xid);
            byte[] Pin(ulong xid);
            byte[] Record(ulong xid,int pages);
            WorkspaceLog OpenJournal(string identity,CancellationToken cancel);
        }

        internal sealed record VerifiedHistory(Publication.History Images,RecordedIntent[] Intents);

        internal sealed record LaterJournal(VerifiedHistory Native,ExistingVolume Candidate,long Generation,
            long Bytes,string Sha256)
        {
            // A newly measured fingerprint establishes consistency only.
            internal bool FreshnessUnknown=>true;
        }

        internal static VerifiedHistory VerifyRecorded(ReadOnlySpan<byte> observed,ulong xid,int count,
            string anchor,IRecordedInput input,CancellationToken cancel=default)
            =>CheckRecorded(observed,xid,count,anchor,input,null,cancel).Native;

        internal static LaterJournal ReviewLaterJournal(ReadOnlySpan<byte> observed,ulong xid,int count,
            string anchor,IRecordedInput input,string journalSha256,CancellationToken cancel=default)
        {
            Need(journalSha256 is {Length:64} && journalSha256.All(char.IsAsciiHexDigitUpper),"later workspace digest");
            var result=CheckRecorded(observed,xid,count,anchor,input,journalSha256,cancel);
            return new(result.Native,result.Candidate!,result.Generation,result.Bytes,journalSha256);
        }

        static (VerifiedHistory Native,ExistingVolume? Candidate,long Generation,long Bytes) CheckRecorded(
            ReadOnlySpan<byte> observed,ulong xid,int count,string anchor,IRecordedInput input,
            string? newer,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(input);
            Need(observed.Length==4<<20,"recorded observation size");
            var snapshot=observed.ToArray();
            try
            {
                var intents=RecordedIntent.Read(xid,count,anchor,input.Intent,cancel);
                var steps=intents.Select(intent=>intent.Expected).ToArray();
                string[] pins=steps.Select(step=>step.Transfer.RecordSha256).ToArray();
                byte[] Read(int index)
                {
                    var step=steps[index];
                    byte[] pin=input.Pin(step.Xid);
                    cancel.ThrowIfCancellationRequested();
                    Need(pin is {Length:32} && Convert.ToHexString(pin)==pins[index] &&
                        step.Transfer.Pages<=2*snapshot.Length/B,"missing record digest or oversized transfer");
                    byte[] data=input.Record(step.Xid,step.Transfer.Pages);
                    cancel.ThrowIfCancellationRequested();
                    Need(data!=null && data.Length==B+step.Transfer.Pages*(8+2*B),"recorded transfer size");
                    return data!;
                }
                var last=steps[^1];
                var images=Publication.RecoverHistory(snapshot,steps[0].OpeningSha256,last.Transfer.ImageSha256,
                    pins,Read,cancel);
                Need(images.First.Checkpoint.Xid+(ulong)count==xid &&
                    images.Latest.Revised.Checkpoint.Xid==xid,"recorded endpoint versions");
                string identity=images.First.WorkspaceId(cancel);
                using var log=input.OpenJournal(identity,cancel);
                Need(newer==null || images.Latest.AtRevised,"later workspace requires a complete recorded image");
                var (rebuilt,candidate)=ProjectRecorded(images.First,log,steps,newer,cancel);
                Need(rebuilt.DigestWithCancellation(cancel)==last.Transfer.ImageSha256 &&
                    !log.FailureObserved,"journal differs from the proposed image");

                // Read the history again after the independent forward pass.
                // Do not certify records which have disappeared in between.
                _=RecordedIntent.Read(xid,count,anchor,input.Intent,cancel);
                for(int i=0;i<count;i++)
                {
                    cancel.ThrowIfCancellationRequested();
                    byte[] data=Read(i);
                    Need(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data))==pins[i],
                        "changed history after replay");
                }
                log.VerifyCommitted(cancel,newer??last.JournalSha256);
                Need(observed.SequenceEqual(snapshot),"observation changed during reconstruction");
                cancel.ThrowIfCancellationRequested();
                return (new(images,intents),candidate,log.Generation,log.FileBytes);
            }
            finally{Array.Clear(snapshot);}
        }
    }
}

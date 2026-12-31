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

        internal static VerifiedHistory VerifyRecorded(ReadOnlySpan<byte> observed,ulong xid,int count,
            string anchor,IRecordedInput input,CancellationToken cancel=default)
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
                var rebuilt=ReplayRecorded(images.First,log,steps,cancel);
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
                log.VerifyCommitted(cancel,last.JournalSha256);
                Need(observed.SequenceEqual(snapshot),"observation changed during reconstruction");
                cancel.ThrowIfCancellationRequested();
                return new(images,intents);
            }
            finally{Array.Clear(snapshot);}
        }
    }
}

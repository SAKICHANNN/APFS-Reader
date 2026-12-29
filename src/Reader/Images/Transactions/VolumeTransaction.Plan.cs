using Apfs.Mount;
using System.Security.Cryptography;

namespace Apfs.Reader.Transactions;

// A batch is one durability boundary. The lists are read-only and every
// After buffer is a detached copy, including between calls to Plan().
internal sealed record ChangedPage(int Block,string BeforeSha256,ReadOnlyMemory<byte> After);
internal sealed record PublicationBatch(PublicationStage Stage,int Generation,IReadOnlyList<ChangedPage> Pages);

internal sealed partial class VolumeTransaction
{
    internal long ExpectedSize=>seed.LongLength;
    internal string PreviousSha256=>anchorOnly?throw new InvalidOperationException("接续底本没有可验证的旧计划。"):
        field??=Digest(seed);
    internal string FinalSha256=>field??=Digest(work);
    static string Digest(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes));

    // Every physical page in this profile changes in at most one phase.
    // Classify the actual diff, so unchanged zero payloads and identical
    // bitmaps do not generate writes. No unclassified write is allowed.
    PublicationStage Phase(int n)
    {
        if(n==0)return PublicationStage.Clean;
        if(n==Current.Map+1)return PublicationStage.Checkpoint;
        if(n==Current.Map)return PublicationStage.Map;
        if(Generation>=4 && n==frames[^4].Map+1)return PublicationStage.Retired;
        if(n>=first && n<next)return n<dataEnd?PublicationStage.Payload:PublicationStage.Objects;
        if(n==Current.Slot || n>=Current.Cib && n<Current.Cib+2 ||
            n>=Current.Data && n<Current.Data+4)return PublicationStage.Space;
        throw new InvalidDataException("APFS cycle: change outside publication plan.");
    }

    internal IReadOnlyList<PublicationBatch> Plan()
    {
        Need(!anchorOnly,"接续底本不能作为旧写入计划。");
        var phases=Enum.GetValues<PublicationStage>().Where(s=>s!=PublicationStage.Blank).ToArray();
        var groups=phases.ToDictionary(s=>s,_=>new List<ChangedPage>());
        for(int n=0;n<blocks;n++)
        {
            var before=seed.AsSpan(n*B,B);
            var after=Page(n);
            if(!before.SequenceEqual(after))
                groups[Phase(n)].Add(new(n,Digest(before),after.ToArray()));
        }
        return Array.AsReadOnly(phases.Select(s=>new PublicationBatch(s,Generation,groups[s].AsReadOnly())).ToArray());
    }

    // Validate candidate memory only. This comparison is a point-in-time
    // check; callers cannot rely on ReadOnlyMemory to freeze an external
    // array or on this check to establish the state of a host file.
    internal void VerifyPlan(ReadOnlySpan<byte> previous,IReadOnlyList<PublicationBatch> batches)
    {
        Need(previous.SequenceEqual(seed),"wrong predecessor");
        ArgumentNullException.ThrowIfNull(batches);
        var expected=Plan();
        Need(batches.Count==expected.Count,"batch count");
        for(int i=0;i<expected.Count;i++)
        {
            var canonical=expected[i];
            var supplied=batches[i];
            if(supplied==null || supplied.Stage!=canonical.Stage || supplied.Generation!=Generation ||
                supplied.Pages==null || supplied.Pages.Count!=canonical.Pages.Count)
                throw new InvalidDataException("APFS cycle: invalid stage or generation.");
            for(int j=0;j<canonical.Pages.Count;j++)
            {
                var actual=supplied.Pages[j];
                var page=canonical.Pages[j];
                // Never index memory using an unverified block number.
                Need(actual!=null && actual.Block==page.Block && actual.BeforeSha256==page.BeforeSha256 &&
                    actual.After.Length==B && actual.After.Span.SequenceEqual(page.After.Span),"invalid page");
            }
        }
    }
}

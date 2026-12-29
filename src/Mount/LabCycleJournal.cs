using Apfs.Core;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Mount;

// Standalone test artifact. The caller must retain the SHA-256 of the exact
// Encode result independently, bound to the intended transaction BEFORE any
// target change. Hashing an unknown record on restart does not establish trust.
// Replacing or rolling back both record and trusted digest is out of scope.
internal static class LabCycleJournal
{
    internal static byte[] Encode(LabCycle plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.EncodeJournal();
    }

    internal static LabCycleRecovery Recover(ReadOnlySpan<byte> record,string trustedRecordSha256,
        ReadOnlySpan<byte> observed)=>LabRecoveryProbe.RecoverJournal(record,trustedRecordSha256,observed);

    // Opt in explicitly at restart. The first 63 transactions of a continuous
    // session keep their v1 encoding. Never reinterpret a rejected version.
    internal static LabCycleRecovery RecoverContinuous(ReadOnlySpan<byte> record,string trustedRecordSha256,
        ReadOnlySpan<byte> observed)=>LabRecoveryProbe.RecoverJournal(record,trustedRecordSha256,observed,allowContinuous:true);
}

internal static partial class LabRecoveryProbe
{
    // Little endian. Header: magic/version, target XID, image bytes, page
    // count, page size, previous and final raw SHA-256. Full predecessor, then
    // sorted (stage, block, old-page digest, complete replacement) records.
    // The seven phases are fixed by the version. Empty phases have no rows.
    static ReadOnlySpan<byte> JournalMagic=>"APFSCJ01"u8;
    // Same fixed-width layout and bounds. v2 is canonical only for XID 65
    // through Int32.MaxValue. No allocation or loop scales with the XID.
    static ReadOnlySpan<byte> ContinuousMagic=>"APFSCJ02"u8;
    const int JournalHeader=88,JournalRow=40+B;

    // Journal versions 1 and 2 describe only the original 4/16 MiB
    // layout. Decode ring positions independently of the current engine.
    const int First=91;
    readonly record struct Frame(int Number,int Start,int End)
    {
        internal int Map=>1+(Number-1)%4*2;
        internal int Data=>9+(Number-1)%13*4;
        internal int Slot=>61+(Number-1)%16;
        internal int Cib=>77+(Number-1)%3*2;
    }

    static int I32(ReadOnlySpan<byte> p,int at)=>ReadInt32LittleEndian(p[at..]);
    static ulong U64(ReadOnlySpan<byte> p,int at)=>ReadUInt64LittleEndian(p[at..]);

    internal static byte[] EncodeJournal(this LabCycle cycle)
    {
        CheckProfile(cycle);
        // Only a session created with StartContinuous can reach XID 65.
        var (seed,_,plan)=Canonical(cycle);
        int pages=plan.Sum(b=>b.Pages.Count);
        Need(pages>0 && pages<=seed.Length/B,"journal page count");
        var bytes=new byte[checked(JournalHeader+seed.Length+pages*JournalRow)];
        (cycle.Generation<=64?JournalMagic:ContinuousMagic).CopyTo(bytes);
        WriteInt32LittleEndian(bytes.AsSpan(8),cycle.Generation);
        WriteInt32LittleEndian(bytes.AsSpan(12),seed.Length);
        WriteInt32LittleEndian(bytes.AsSpan(16),pages);
        WriteInt32LittleEndian(bytes.AsSpan(20),B);
        Convert.FromHexString(cycle.PreviousSha256).CopyTo(bytes,24);
        Convert.FromHexString(cycle.FinalSha256).CopyTo(bytes,56);
        seed.CopyTo(bytes,JournalHeader);
        int at=JournalHeader+seed.Length;
        foreach(var batch in plan)
        foreach(var page in batch.Pages)
        {
            WriteInt32LittleEndian(bytes.AsSpan(at),(int)batch.Stage);
            WriteInt32LittleEndian(bytes.AsSpan(at+4),page.Block);
            Convert.FromHexString(page.BeforeSha256).CopyTo(bytes,at+8);
            page.After.Span.CopyTo(bytes.AsSpan(at+40,B));
            at+=JournalRow;
        }
        Need(at==bytes.Length,"journal length");
        return bytes;
    }

    internal static LabCycleRecovery RecoverJournal(ReadOnlySpan<byte> encoded,string trusted,ReadOnlySpan<byte> observed,
        bool allowContinuous=false)
    {
        // Cap the frozen copy by the caller's observed geometry. Do not read
        // the record's page count or length to size a buffer.
        Need(observed.Length is (4<<20) or (16<<20),"unsupported observed geometry");
        int deltaBytes=encoded.Length-JournalHeader-observed.Length;
        Need(deltaBytes>=JournalRow &&
            deltaBytes<=observed.Length/B*JournalRow && deltaBytes%JournalRow==0 &&
            trusted is {Length:64} && trusted.All(char.IsAsciiHexDigit),
            "missing journal trust anchor or unsupported size");
        // Freeze the bounded buffer before hashing. No field, offset or
        // allocation derived from the record is used before authenticating it.
        var data=encoded.ToArray();
        Need(Digest(data).Equals(trusted,StringComparison.OrdinalIgnoreCase),"untrusted recovery journal");
        int xid=I32(data,8),length=I32(data,12),pages=I32(data,16);
        Need(xid>=2 && (xid<=64 || allowContinuous) &&
            data.AsSpan(0,8).SequenceEqual(xid<=64?JournalMagic:ContinuousMagic) &&
            length==observed.Length && I32(data,20)==B && pages==deltaBytes/JournalRow,
            "journal geometry, version or count");
        string prior=Convert.ToHexString(data.AsSpan(24,32)),final=Convert.ToHexString(data.AsSpan(56,32));
        ReadOnlyMemory<byte> seed=data.AsMemory(JournalHeader,length);
        Need(U64(seed.Span,16)==(ulong)xid-1 && Digest(seed.Span)==prior,"journal predecessor");
        var work=seed.ToArray();
        var phases=new LabCycleStage[length/B];
        LabCycleStage last=LabCycleStage.Blank;
        int previous=-1;
        Span<byte> digest=stackalloc byte[32];
        for(int at=JournalHeader+length;at<data.Length;at+=JournalRow)
        {
            var stage=(LabCycleStage)I32(data,at);
            int block=I32(data,at+4);
            Need(stage is >=LabCycleStage.Retired and <=LabCycleStage.Clean &&
                (stage>last || stage==last && block>previous) && (uint)block<(uint)phases.Length &&
                phases[block]==LabCycleStage.Blank,"invalid, duplicate or unordered journal page");
            var page=work.AsSpan(block*B,B);
            var replacement=data.AsSpan(at+40,B);
            SHA256.HashData(page,digest);
            Need(digest.SequenceEqual(data.AsSpan(at+8,32)) && !page.SequenceEqual(replacement),"journal page preimage or no-op");
            replacement.CopyTo(page);
            phases[block]=stage;
            last=stage;
            previous=block;
        }
        Need(U64(work,16)==(ulong)xid && Digest(work)==final,"journal result");
        var before=JournalEndpoint(seed,xid-1);
        var after=JournalEndpoint(work,xid);
        Need(before.Origin==after.Origin,"different journal origins");
        CheckJournalPhases(seed.Span,work,after.Frame,after.DataEnd,phases);
        return MatchSectors(seed.Span,work,observed,prior,final,phases);
    }

    sealed class JournalSource(ReadOnlyMemory<byte> image):ISource
    {
        public long Length=>image.Length;
        public void Read(long offset,Span<byte> destination)
        {
            Bounds.Require(Length,offset,destination.Length);
            image.Span.Slice((int)offset,destination.Length).CopyTo(destination);
        }
        public void Dispose(){}
    }

    // Decode both complete endpoints independently. A page table cannot
    // declare its own checkpoint order, allocator window or payload range.
    static (LabCycleOrigin Origin,Frame Frame,int DataEnd) JournalEndpoint(ReadOnlyMemory<byte> bytes,int xid)
    {
        using var input=new JournalSource(bytes);
        var box=new Container(input);
        int blocks=bytes.Length/B;
        Need(box.BlockSize==B && box.Capacity==bytes.Length && U64(bytes.Span,16)==(ulong)xid &&
            box.Latest.Xid==(ulong)xid && box.Checkpoints.Count==Math.Min(xid,3),"journal checkpoint window");
        LabCycleOrigin? origin=null;
        Frame current=default;
        int endOfData=0,expected=xid;
        foreach(var cp in box.Checkpoints)
        {
            var frame=new Frame(expected,0,0);
            var view=box.Inspect(cp);
            Need(cp.Xid==(ulong)expected && cp.Block==frame.Map+1 && cp.ObjectMap>=90 && cp.ObjectMap<blocks &&
                view.Volumes.Count==1,"journal checkpoint position");
            var volume=view.Volumes[0];
            var c=view.Read(volume);
            Need(!c.Partial && volume.Xid==cp.Xid && volume.Block==cp.ObjectMap-2 && volume.Snapshots==0 &&
                c.VolumeSpace.Consistent && view.CheckSpace(c).Consistent && c.Root.Inode!=null &&
                c.Allocations is {Complete:true,Conflicts:0,Unchecked:0},"journal volume or allocation");
            var id=LabCycleOrigin.Checked(new(bytes.Length>>20,box.Uuid,volume.Uuid,volume.Name,c.Root.Inode!.Created.Word));
            origin??=id;
            Need(origin==id,"journal identity changed within checkpoint window");
            if(expected==xid && xid>1)
            {
                Need(volume.AllocatedBlocks<=(ulong)blocks,"journal volume range");
                int start=(int)volume.Block-(int)volume.AllocatedBlocks+1;
                int end=(int)cp.ObjectMap+1;
                Need(start>=First && end<=blocks-Math.Max(16,blocks/100) && start+7<=end,"journal allocation run");
                current=new(xid,start,end);
                endOfData=start;
                int count=0;
                foreach(var e in c.Root.Descendants())
                {
                    Need(++count<=1536 && (e.IsFolder || e.Readable && e.VisibleNames==1) && !e.Renamed &&
                        e.Length>=0 && e.Length<=bytes.Length,"journal entry");
                    if(!e.IsFolder)endOfData+=((int)e.Length+B-1)/B;
                }
                Need(endOfData+7<=end,"journal payload range");
            }
            c.Verify();
            expected--;
        }
        if(xid==1)Need(Digest(bytes.Span)==LabCycle.BlankSha256(origin!),"noncanonical journal mother image");
        return (origin!,current,endOfData);
    }

    static void CheckJournalPhases(ReadOnlySpan<byte> seed,ReadOnlySpan<byte> work,Frame f,int dataEnd,
        LabCycleStage[] stages)
    {
        int retired=f.Number>=4?new Frame(f.Number-3,0,0).Map+1:-1;
        Need(stages[0]==LabCycleStage.Clean && stages[f.Map]==LabCycleStage.Map &&
            stages[f.Map+1]==LabCycleStage.Checkpoint && (retired<0 || stages[retired]==LabCycleStage.Retired &&
            !work.Slice(retired*B,B).ContainsAnyExcept((byte)0)),"journal publication or retirement");
        // The allocator excludes the union of all three predecessor bitmaps,
        // including the one whose checkpoint this transaction will retire.
        for(int age=1;age<=3 && age<f.Number;age++)
        {
            var bitmap=seed.Slice((new Frame(f.Number-age,0,0).Cib+1)*B,B);
            for(int n=f.Start;n<f.End;n++)
                Need((bitmap[n/8]&(1<<(n%8)))==0,"journal reuses a claimed main page");
        }
        for(int n=0;n<stages.Length;n++)
        {
            if(stages[n]==LabCycleStage.Blank)continue;
            var phase=n==0?LabCycleStage.Clean:n==f.Map+1?LabCycleStage.Checkpoint:
                n==f.Map?LabCycleStage.Map:n==retired?LabCycleStage.Retired:
                n>=f.Start && n<f.End?(n<dataEnd?LabCycleStage.Payload:LabCycleStage.Objects):
                n==f.Slot || n>=f.Cib && n<f.Cib+2 || n>=f.Data && n<f.Data+4?LabCycleStage.Space:
                LabCycleStage.Blank;
            Need(phase==stages[n],"journal page in wrong stage or outside the transaction");
        }
    }
}

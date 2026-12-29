using Apfs.Core;
namespace Apfs.Export;

internal sealed partial class BatchInputs
{
    internal OutputDirectory CoverageDirectory(int batch)=>pins[batch-1].dir;
    internal (BatchIdentity Identity,AuditReceipt Receipt) ReadCoverage(PreviousBatch batch,int number,
        AuditReceipt.Allowance allowance,Action<AuditObservation> observe,CancellationToken cancel)
    {
        var (dir,journal,key)=Open(batch.Folder,null,cancel);
        var stamp=OutputDirectory.CheckStream(journal);
        var receipt=AuditReceipt.Read(journal,cancel,true,allowance,observe);
        if(receipt.Snapshot is {Length:>1024} || receipt.Snapshot?.Contains('\0')==true)
            throw new InvalidDataException($"第 {number} 批的快照名称无效。");
        if(receipt.IndependentManifest!=null)
            throw new InvalidDataException($"第 {number} 批是独立核对记录，请单独复核，不能用于普通路径覆盖。");
        if(batch.Expected!=null && !receipt.Hash.Equals(batch.Expected,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"第 {number} 批与提供的记录 SHA-256 不符。");
        if(OutputDirectory.CheckStream(journal)!=stamp)throw new IOException($"第 {number} 批记录在读取时变化。");
        return (new(dir.Job,key,stamp,receipt.Hash),receipt);
    }
}

public sealed partial class BatchCoverage
{
    public static BatchCoverage Preview(IReadOnlyList<PreviousBatch> batches,int? baseline=null,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        if(batches.Count is <1 or >Supplement.MaxBatches)throw new ArgumentException($"请明确选择 1 到 {Supplement.MaxBatches} 个批次。");
        var requests=batches.ToArray();
        if(baseline is <1 || baseline>requests.Length)throw new ArgumentException("请指定有效的基准批次序号。");
        foreach(var b in requests)
        {
            if(string.IsNullOrWhiteSpace(b?.Folder))throw new ArgumentException("请指定旧批次目录。");
            if(b.Expected is {} sha && (sha.Length!=64 || !sha.All(char.IsAsciiHexDigit)))
                throw new ArgumentException("请提供完整的核对记录 SHA-256。");
        }
        var inputs=new BatchIdentity[requests.Length];
        var summaries=new CoverageBatch[requests.Length];
        var hashes=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowance=new AuditReceipt.Allowance();
        var groups=new Dictionary<string,List<CoverageCandidate>>(StringComparer.OrdinalIgnoreCase);
        var order=new List<CoverageCandidate>();
        // The same original slot at two output paths is ambiguous. Do not
        // join it by inode, case folding, apparent basename or normalized text.
        var slots=new Dictionary<(string Source,string? Attribute),string>();
        var ambiguous=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long chars=0;
        int observations=0;
        using var opened=new BatchInputs();
        for(int i=0;i<requests.Length;i++)
        {
            int number=i+1;
            progress?.Report(new($"读取第 {number} / {requests.Length} 批记录，未读取副本正文",i,requests.Length));
            void Observe(AuditObservation line)
            {
                if((observations&255)==0)cancel.ThrowIfCancellationRequested();
                chars+=line.Path.Length+line.Source.Length+(line.Attribute?.Length??0)+(line.IdentityNotice?.Length??0);
                if(++observations>MaxObservations || chars>MaxCharacters)
                    throw new NotSupportedException("选中记录合计超过 300,000 项或 64 Mi 字符，请减少批次。");
                ValidateSlot(line);
                var candidate=new CoverageCandidate(number,line.Record,line.Path,line.Source,line.ObjectId,line.Attribute,
                    line.Size,line.Digest,line.IdentityNotice,line.Record is "verified" or "folder"?CoverageCheck.Pending:CoverageCheck.NotEligible);
                if(candidate.Check==CoverageCheck.NotEligible)
                    candidate=candidate with {Reason=line.Record switch
                    {
                        "failed"=>"原批次未通过，不能用作已验证副本。",
                        "interrupted"=>"原批次在此项中断。",
                        _=>"原批次跳过此项。"
                    }};
                var slot=(line.Source,line.Attribute);
                if(!slots.TryAdd(slot,line.Path) && slots[slot]!=line.Path)
                {
                    ambiguous.Add(line.Path);
                    ambiguous.Add(slots[slot]);
                }
                if(!groups.TryGetValue(line.Path,out var members))groups.Add(line.Path,members=[]);
                if(baseline==number || baseline==null && members.Count==0)order.Add(candidate);
                members.Add(candidate);
            }
            var (identity,r)=opened.ReadCoverage(requests[i],number,allowance,Observe,cancel);
            if(!hashes.Add(r.Hash))throw new InvalidDataException("同一份核对记录不能重复计入，请分别复核。");
            if(i!=0 && (r.Volume!=summaries[0].Volume || r.Xid!=summaries[0].Xid ||
                r.Snapshot!=summaries[0].Snapshot || r.Historical!=summaries[0].Historical))
                throw new InvalidDataException($"第 {number} 批的卷、版本、快照或历史状态不同，请分别核对。");
            inputs[i]=identity;
            summaries[i]=new(number,r.Hash,requests[i].Expected!=null,r.Format,r.Volume,r.Xid,r.Snapshot,
                r.Historical,r.Partial,r.Finished,r.Complete,r.Planned,r.Entries,r.Folders,r.Failed,r.Skipped,r.Interrupted,
                r.Planned-r.Entries-r.Failed-r.Skipped-r.Interrupted,r.PlannedFolders-r.Folders,r.PriorWarnings,
                r.PreviousDifferences,r.IdentityWarnings,r.PriorIdentityWarnings,r.PreviousReceipts,r.AlreadyMatched,r.MatchedFolders)
                {InheritedHistoryNeedsReview=r.InheritedHistoryNeedsReview};
        }
        for(int i=0;i<summaries.Length;i++)
            summaries[i]=summaries[i] with {UnselectedReceipts=summaries[i].PreviousReceipts.Count(h=>!hashes.Contains(h))};
        // Compare only output slots in scope, after checking all view identities.
        // Other batches can supply candidates for those slots, not extra scope.
        var evidence=new StreamEvidence();
        for(int i=0;i<order.Count;i++)
        {
            if((i&255)==0)cancel.ThrowIfCancellationRequested();
            foreach(var c in groups[order[i].Path])evidence.Add(c);
        }
        var rows=new CoverageRow[order.Count];
        for(int i=0;i<rows.Length;i++)
        {
            if((i&255)==0)cancel.ThrowIfCancellationRequested();
            var anchor=order[i];
            rows[i]=Resolve(i+1,anchor,groups[anchor.Path],ambiguous.Contains(anchor.Path),evidence);
        }
        cancel.ThrowIfCancellationRequested();
        try{return new(inputs,Array.AsReadOnly(summaries),baseline,rows);}
        catch(OverflowException ex){throw new InvalidDataException("候选副本字节总数超出上限。",ex);}
    }

    static void ValidateSlot(AuditObservation line)
    {
        // Never use the APFS name as a host path. A literal backslash is
        // legal in this representation, while slash separates components.
        if(line.Source.Contains('\0') || line.Attribute?.Contains('\0')==true ||
            line.Source=="/" && line.Attribute==null || line.Record is "verified" or "folder" && line.ObjectId==0)
            throw new InvalidDataException("记录缺少可靠的来源路径或对象身份。");
        if(line.Path.AsSpan().Count('\\')>256 || line.Attribute is {Length:>1024})
            throw new InvalidDataException("输出路径层级或属性名超出范围。");
        if(line.Source=="/")return;
        var path=line.Source.AsSpan(1);
        int depth=0;
        foreach(var part in path.Split('/'))
            if(++depth>256 || path[part].Length>1024 || path[part] is "" or "." or "..")throw new InvalidDataException("来源路径含有无效名称。");
    }

    // Paths can be hard links. Preserve each name and compare the stream's
    // claimed bytes, not timestamps or the bytes of a different attribute.
    // Zero and null are sticky conflict markers rather than winning claims.
    sealed class StreamEvidence
    {
        readonly Dictionary<string,ulong> owners=new(StringComparer.Ordinal);
        readonly Dictionary<(ulong Id,string? Attribute),CoverageCandidate?> streams=[];

        internal void Add(CoverageCandidate c)
        {
            if(c.ObjectId==0)return;
            if(!owners.TryAdd(c.Source,c.ObjectId) && owners[c.Source]!=c.ObjectId)
                owners[c.Source]=0;
            if(c.Record!="verified")return;
            var key=(c.ObjectId,c.Attribute);
            if(!streams.TryAdd(key,c) && streams[key] is {} other &&
                (c.Size!=other.Size || !string.Equals(c.Digest,other.Digest,StringComparison.OrdinalIgnoreCase)))
                streams[key]=null;
        }

        internal string? Conflict(CoverageCandidate c)
        {
            if(c.ObjectId==0)return null;
            if(owners[c.Source]==0)return "同一卷内原始路径对应多个对象编号。";
            if(c.Record=="verified" && streams[(c.ObjectId,c.Attribute)]==null)
                return "同一对象的同一数据流在已验证记录中的大小或摘要不一致。";
            return null;
        }
    }

    static CoverageRow Resolve(int number,CoverageCandidate anchor,List<CoverageCandidate> members,bool conflict,
        StreamEvidence evidence)
    {
        string? conflictReason=conflict?"同一卷内路径和分支对应多个输出名称。":null;
        bool eligible=false,review=false,folder=anchor.Record=="folder";
        long? size=null;
        string? digest=null;
        foreach(var c in members)
        {
            conflictReason??=evidence.Conflict(c);
            if(c.Path!=anchor.Path || c.Source!=anchor.Source || c.ObjectId!=anchor.ObjectId ||
                c.Attribute!=anchor.Attribute || (c.Record=="folder")!=folder)
                conflictReason??="输出名称、来源路径、对象或分支类型不一致。";
            if(c.Size!=null && size!=null && size!=c.Size)conflictReason??="记录大小不一致。";
            if(c.Digest!=null && digest!=null && !c.Digest.Equals(digest,StringComparison.OrdinalIgnoreCase))
                conflictReason??="记录中的 SHA-256 不一致。";
            size??=c.Size;
            digest??=c.Digest;
            if(c.Check==CoverageCheck.Pending)eligible=true;
            if(c.IdentityNotice!=null || c.ObjectId==0 || c.Attribute==null && c.Path[2..].Replace('\\','/')!=c.Source)
                review=true;
        }
        conflict=conflictReason!=null;
        if(conflict)
        {
            for(int i=0;i<members.Count;i++)
                if(members[i].Check==CoverageCheck.Pending)members[i]=members[i] with {Check=CoverageCheck.Conflict,Reason=conflictReason};
            // No common expected length or digest can be asserted here.
            digest=null;size=null;
        }
        return new(number,anchor.Path,anchor.Source,anchor.ObjectId,anchor.Attribute,folder,size,digest,review,
            conflict?CoverageStatus.Conflict:eligible?CoverageStatus.Pending:CoverageStatus.NoRecord,members.AsReadOnly()){ConflictReason=conflictReason};
    }
}

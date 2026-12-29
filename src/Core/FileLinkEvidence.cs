using static Apfs.Core.Bytes;
namespace Apfs.Core;

internal sealed partial class FileTree
{
    // Apple File System Reference, j_inode_val_t, Extended Fields and Siblings.
    // A directory entry names an inode. The optional sibling ID identifies one
    // path to that inode. Record types 5 and 12 describe opposite directions.
    // All evidence here belongs to this FileTree's exact volume and view.
    sealed class Sibling
    {
        public ulong LinkFile,Parent,MapFile;
        public string? Name;
        public bool Seen,Repeated,Ambiguous,Primary;
    }
    readonly Dictionary<ulong,int> siblingIds=[];
    readonly List<Sibling> siblings=[];
    readonly Dictionary<(ulong Parent,string Name),ulong> siblingSlots=[];
    readonly Dictionary<(ulong Parent,string Name),bool> displaced=[];
    const int MaxSiblings=250_000;
    long siblingNameBytes;
    bool evidenceIncomplete;

    void IncompleteEvidence()
    {
        if(evidenceIncomplete)return;
        evidenceIncomplete=true;
        log.Add("link.incomplete","部分硬链接辅助记录无效或超过内存预算，目录项归属需要核对。");
    }

    // Keep the link record compact even on volumes with millions of ordinary
    // files. No evidence takes slot zero. A malformed extension takes -1.
    int SiblingIndex(ulong sid)
    {
        if(sid is 0 or >IdMask){IncompleteEvidence();return -1;}
        if(siblingIds.TryGetValue(sid,out int known))return known;
        if(siblings.Count>=MaxSiblings){IncompleteEvidence();return -1;}
        siblings.Add(new());
        siblingIds.Add(sid,siblings.Count);
        return siblings.Count;
    }

    int DirectoryEvidence(ReadOnlySpan<byte> extra)
    {
        if(extra.IsEmpty)return 0;
        try
        {
            int n=ValidateExtendedFields(extra),pos=4+4*n;
            for(int i=0;i<n;i++)
            {
                int at=4+4*i,size=extra.U16(at+2);
                if(extra[at]==1)
                {
                    Need(size==8,"硬链接编号长度无效。");
                    ulong sid=extra.U64(pos);
                    if(sid is 0 or >IdMask)return -1;
                    int slot=SiblingIndex(sid);
                    if(slot>0)
                    {
                        var evidence=siblings[slot-1];
                        evidence.Repeated|=evidence.Seen;
                        evidence.Seen=true;
                    }
                    return slot;
                }
                pos+=(size+7)&~7;
            }
            return 0;
        }
        // This exact DREC still excludes its own slot and target from detached
        // candidates, so a malformed extension need not discard other hints.
        catch(InvalidDataException){return -1;}
    }

    void ParseSibling(int type,ulong id,ReadOnlySpan<byte> key,ReadOnlySpan<byte> value)
    {
        if(type==12)
        {
            Need(key.Length==8 && value.Length==8 && value.U64(0) is >0 and <=IdMask,"硬链接反向映射无效。");
            int slot=SiblingIndex(id);
            if(slot<0)return;
            var item=siblings[slot-1];
            if(item.MapFile!=0){item.Ambiguous=true;IncompleteEvidence();return;}
            item.MapFile=value.U64(0);
            return;
        }
        Need(key.Length==16 && id!=0 && value.Length>=12 && value.U64(0) is >0 and <=IdMask &&
            value.U16(8)==value.Length-10 && value.Length<=1034 && value[^1]==0 &&
            value[10..^1].IndexOfAny((byte)0,(byte)'/')<0,"硬链接目录信息无效。");
        int index=SiblingIndex(key.U64(8));
        if(index<0)return;
        var link=siblings[index-1];
        if(link.LinkFile!=0){link.Ambiguous=true;IncompleteEvidence();return;}
        siblingNameBytes+=32+2L*value.Length;
        if(siblingNameBytes>32<<20){IncompleteEvidence();return;}
        string name=Utf8.GetString(value[10..^1]);
        Need(name is not ("." or ".."),"硬链接名称无效。");
        link.LinkFile=id;
        link.Parent=value.U64(0);
        link.Name=name;
        if(!siblingSlots.TryAdd((link.Parent,name),id))siblingSlots[(link.Parent,name)]=0;
    }

    void IndexIdentities()
    {
        int processed=0;
        foreach(var row in siblings)
        {
            if((processed++&4095)==0)cancel.ThrowIfCancellationRequested();
            if(row.LinkFile!=0 && inodes.TryGetValue(row.LinkFile,out var file))file.HasSiblingEvidence=true;
            if(row.MapFile!=0 && inodes.TryGetValue(row.MapFile,out var mapped))mapped.HasSiblingEvidence=true;
        }
        // Include raw directory references from unreachable parents. A partial
        // traversal must not turn several observed references into a single one.
        foreach(var links in byParent.Values)
        {
            cancel.ThrowIfCancellationRequested();
            links.Sort((x,y)=>{int order=StringComparer.Ordinal.Compare(x.Name,y.Name);return order!=0?order:x.Id.CompareTo(y.Id);});
            foreach(var link in links)
            {
                if((processed++&4095)==0)cancel.ThrowIfCancellationRequested();
                if(inodes.TryGetValue(link.Id,out var target))target.Incoming++;
            }
        }
        // A swapped-out hard link need not be the primary link. Both helpers
        // can describe a real slot that now points to a single-link inode whose
        // own exact primary slot, in turn, points back at the displaced target.
        var confirmed=new Dictionary<ulong,(int Count,ulong Lowest,Sibling First)>();
        foreach(var (sid,slotIndex) in siblingIds)
        {
            if((processed++&4095)==0)cancel.ThrowIfCancellationRequested();
            var witness=siblings[slotIndex-1];
            if(witness.Name==null || witness.LinkFile!=witness.MapFile ||
               !RawSlot(witness.Parent,witness.Name,out var row) || row.Evidence!=slotIndex ||
               !ConfirmedTarget(witness.Parent,row,out ulong target))continue;
            if(row.Id==target)
            {
                if(!confirmed.TryGetValue(target,out var prior))confirmed[target]=(1,sid,witness);
                else confirmed[target]=sid<prior.Lowest?(prior.Count+1,sid,witness):(prior.Count+1,prior.Lowest,prior.First);
                continue;
            }
            if(bad.Contains(row.Id) || !inodes.TryGetValue(row.Id,out var own) || own.Kind!=EntryKind.File || !Single(own) ||
               own.PrimaryName==null || !RawSlot(own.Parent,own.PrimaryName,out var other) ||
               other.Id!=target || other.Evidence!=0 || siblingSlots.ContainsKey((own.Parent,own.PrimaryName)))continue;
            var original=inodes[target];
            var slot=(own.Parent,own.PrimaryName);
            bool corroborated=own.Parent!=witness.Parent && original.ReferenceCount>1 &&
                original.Incoming==original.ReferenceCount;
            if(!displaced.TryAdd(slot,corroborated))displaced[slot]=false;
        }
        // Lowest sibling ID denotes the primary link. A partial set cannot
        // establish it, and even a complete set is used only for an advisory.
        foreach(var (id,set) in confirmed)
        {
            if((processed++&4095)==0)cancel.ThrowIfCancellationRequested();
            var file=inodes[id];
            if(set.Count>1 && file.Incoming==set.Count && file.ReferenceCount==set.Count)set.First.Primary=true;
        }
    }

    readonly record struct IdentityCheck(string? Message,bool Blocked=false,bool Partial=true);
    bool ConfirmedTarget(ulong parent,Link link,out ulong other)
    {
        other=0;
        if(link.Evidence<=0)return false;
        var proof=siblings[link.Evidence-1];
        if(proof.Ambiguous || proof.Repeated || proof.LinkFile==0 || proof.MapFile!=proof.LinkFile ||
           proof.Parent!=parent || proof.Name!=link.Name ||
           siblingSlots.GetValueOrDefault((parent,link.Name))!=proof.LinkFile)return false;
        other=proof.LinkFile;
        return !bad.Contains(other) && inodes.GetValueOrDefault(other)?.Kind==EntryKind.File;
    }

    // Look up a unique raw directory slot. Never compare the translated Windows
    // name, infer a path from an inode, or use a stream or clone as an identity.
    bool RawSlot(ulong parent,string name,out Link result)
    {
        result=default;
        if(!byParent.TryGetValue(parent,out var rows) ||
           bad.Contains(parent) || inodes.GetValueOrDefault(parent)?.Kind!=EntryKind.Folder)return false;
        int lo=0,hi=rows.Count;
        while(lo<hi)
        {
            int mid=lo+(hi-lo)/2;
            if(StringComparer.Ordinal.Compare(rows[mid].Name,name)<0)lo=mid+1;else hi=mid;
        }
        if(lo==rows.Count || rows[lo].Name!=name || lo+1<rows.Count && rows[lo+1].Name==name)return false;
        result=rows[lo];
        return result.Type is 0 or 8;
    }

    static bool Single(Inode file)=>file.ReferenceCount==1 && file.Incoming==1 && !file.HasSiblingEvidence;

    // An isolated parent or spelling mismatch is not enough. Require distinct
    // parents, reciprocal exact inode claims and two actual directory records.
    bool Crossed(ulong parent,Link link,Inode file)
    {
        return link.Evidence==0 && Single(file) && file.Parent!=parent && file.PrimaryName!=null &&
            !StringComparer.OrdinalIgnoreCase.Equals(file.PrimaryName,link.Name) &&
            RawSlot(file.Parent,file.PrimaryName,out var opposite) && opposite.Evidence==0 &&
            opposite.Id!=link.Id && !bad.Contains(opposite.Id) &&
            inodes.TryGetValue(opposite.Id,out var other) && other.Kind==EntryKind.File &&
            other.Parent==parent && other.PrimaryName==link.Name && Single(other);
    }

    IdentityCheck CheckIdentity(ulong parent,Link link,Inode file)
    {
        if(bad.Contains(link.Id))return default;
        if(ConfirmedTarget(parent,link,out ulong expected) && expected!=link.Id)
            return new("目录项的目标与该路径的硬链接记录及反向映射冲突，已暂停读取。",true);
        if(displaced.TryGetValue((parent,link.Name),out bool crossed))
            return crossed?new("该路径与另一目录的硬链接和主名称记录交叉冲突，已暂停读取。",true):
                new("该名称还出现在有归属冲突的硬链接记录中，需核对文件归属。");
        if(Crossed(parent,link,file))
            return new("两个目录项与各自的父目录和主名称记录交叉冲突，已暂停读取。",true);
        if(link.Evidence<0)return new("目录项的硬链接扩展信息无法确认。");
        if(link.Evidence>0)
        {
            var proof=siblings[link.Evidence-1];
            if(proof.Ambiguous || proof.Repeated || proof.MapFile!=0 && proof.MapFile!=link.Id ||
               siblingSlots.TryGetValue((parent,link.Name),out ulong claim) && claim!=link.Id ||
               proof.LinkFile!=0 && (proof.LinkFile!=link.Id || proof.Parent!=parent))
                return new("目录项与硬链接辅助记录不一致，需核对文件归属。");
            if(proof.Name!=null && proof.Name!=link.Name)
                return new("目录项与硬链接记录的名称写法不同。",Partial:false);
            if(proof.Primary)
            {
                if(file.Parent!=parent)return new("主硬链接与文件记录的父目录编号不一致，需核对文件归属。");
                if(file.PrimaryName!=null && file.PrimaryName!=link.Name)
                    return new("主硬链接与文件记录的名称写法不同。",Partial:false);
            }
        }
        else if(siblingSlots.TryGetValue((parent,link.Name),out ulong claimed) && claimed!=link.Id)
            return new("此目录名另有硬链接记录，需核对文件归属。");
        else if(Single(file))
        {
            if(file.Parent!=parent)return new("目录项与文件记录的父目录编号不一致，需核对文件归属。");
            if(file.PrimaryName!=null && file.PrimaryName!=link.Name)
                return new("目录项与文件记录的名称写法不同。",Partial:false);
        }
        return default;
    }
}

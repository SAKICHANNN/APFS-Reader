using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class VolumeTransaction
{
    internal sealed record AnchorRevision(VolumeRevision[] Rows,int Header,int TreePages,ulong RootChanged);

    internal static (int Start,int Limit) AnchorSlot(SingleChunkLayout g,int xid)
    {
        int width=SlotPages(g),start=checked(g.First+(xid-2)%VolumeSlots*width);
        Need(xid>=2 && g.InMainArea(start,width),"invalid anchored history slot");
        return(start,start+width);
    }

    sealed record Reconstruction(VolumeOrigin Origin,int Latest,byte[] Key,byte[] Disk,byte[] Model,
        AnchorRevision[] Revisions,ulong[] NextOid);

    // FromAnchor has no accepting path for a low XID. ReopenSource has
    // already authenticated its own pinned file and read all five catalogs.
    // All pages used below are reread into a private, hash-bound baseline.
    internal static VolumeTransaction FromAnchor(ReopenSource source,VolumeOrigin origin,ReopenReceipt proof,
        string trustedKey,AnchorRevision[] revisions,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var key=ParseKey(trustedKey,proof.Xid,proof.Bytes,proof.Sha256)??
            throw new InvalidDataException("请核对独立保存的接续凭据与整卷摘要。");
        Need(revisions.Length==KeyFrames &&
            origin.MiB==I32(key,8) && origin.Container==proof.ContainerId &&
            origin.Volume==proof.VolumeId && origin.Label==proof.Label,"anchor identity");
        var disk=new byte[checked((int)proof.Bytes)];
        source.ReadAnchorImage(disk,proof,cancel);
        Need(Digest(disk).Equals(proof.Sha256,StringComparison.OrdinalIgnoreCase),
            "anchor image digest");
        cancel.ThrowIfCancellationRequested();
        var blank=Blank(origin);
        var g=SingleChunkLayout.For(origin.MiB);
        int end=g.First+VolumeSlots*SlotPages(g);
        Need(blank.AsSpan(g.Catalog*B,(g.First-g.Catalog)*B).SequenceEqual(
            disk.AsSpan(g.Catalog*B,(g.First-g.Catalog)*B)) &&
            !disk.AsSpan(end*B).ContainsAnyExcept((byte)0),"blank objects or reserved tail");

        // Virtual node IDs advance by exactly one per non-root catalog
        // page. Work backwards from the authenticated, independently read NX.
        var high=new ulong[KeyFrames];
        ulong oid=U64(disk,88);
        Need(oid==U64(key,92) && U64(disk,984)==U64(key,100),"NX counters disagree with receipt");
        for(int i=KeyFrames-1;i>=0;i--)
        {
            int pages=revisions[i].TreePages;
            Need(pages is >0 and <=1536+MetadataReserve &&
                oid>=SingleChunkLayout.FirstNode+(ulong)(pages-1) &&
                oid<=SingleChunkLayout.FirstNode+(ulong)(proof.Xid-5+i)*(1536+MetadataReserve-1),
                "historical virtual object high water");
            high[i]=oid;
            oid-=(ulong)(pages-1);
        }
        var context=new Reconstruction(origin,proof.Xid,key,disk,blank,revisions,high);
        VolumeTransaction? prior=null;
        for(int i=0;i<KeyFrames;i++)
        {
            cancel.ThrowIfCancellationRequested();
            prior=new(context,prior,i,cancel);
        }
        cancel.ThrowIfCancellationRequested();
        return prior!;
    }

    // Re-encode into a canonical blank. The two oldest main slots no
    // longer have live descriptors. The remaining three get brand new
    // space objects, CP maps and NX pages using the production writer.
    // No intermediate transaction is returned or accepted as a plan.
    VolumeTransaction(Reconstruction state,VolumeTransaction? old,int index,CancellationToken cancel)
    {
        Origin=state.Origin;
        layout=SingleChunkLayout.For(Origin.MiB);
        blocks=layout.Blocks;
        Generation=state.Latest-4+index;
        policy=Policy.Volume;
        explicitIds=anchorOnly=true;
        work=seed=state.Model;
        var revision=state.Revisions[index];
        var (start,limit)=AnchorSlot(layout,Generation);
        first=next=start;
        Need(revision.Header>=start+4 && revision.Header<=limit-3,"APSB outside fixed history slot");
        plannedEnd=revision.Header+3;
        Need(plannedEnd-first==I32(state.Key,48+4*index),"slot length disagrees with receipt");
        var frame=new Frame(Generation,first,plannedEnd,layout);
        // Only for the first slot's template pointers, use the immutable
        // blank APSB and OMAP headers. This is never an allocation claim.
        frames=old==null?[new(Generation-1,layout.Catalog,First,layout),frame]:[..old.frames,frame];
        var header=state.Disk.AsSpan(revision.Header*B,B);
        Modified=U64(header,256);
        NextObjectId=U64(header,176);
        rootChanged=revision.RootChanged;
        Need(Modified>=(old?.Modified??Created) && Modified<=long.MaxValue-2 &&
            rootChanged>=Created && rootChanged<=Modified && NextObjectId is >=16 and <=IdMask,
            "invalid anchored times or inode high water");

        CheckVolumeInput(revision.Rows);
        var input=Explicit(old,revision.Rows);
        Need(old==null?NextObjectId>=input.Catalog.NextObjectId:
            NextObjectId==input.Catalog.NextObjectId && rootChanged==input.RootChanged,
            "anchored ID reuse, root change or unexpected high water");
        items=input.Items;
        var catalog=input.Catalog with{NextObjectId=NextObjectId};
        starts=catalog.DataStarts;
        Need(MainPages(catalog)==plannedEnd-first,"history tree geometry");
        var root=catalog.Records.Single(r=>U64(r.Key,0)==((3UL<<60)|2)).Value;
        W64(root,24,rootChanged);
        W64(root,32,rootChanged);
        foreach(var (id,data) in input.Payloads.OrderBy(p=>p.Key))
        {
            cancel.ThrowIfCancellationRequested();
            int at=Reserve((data.Length+B-1)/B);
            Need(starts[id]==(ulong)at,"history physical extent");
            // The blank model provides zero padding. Never copy file slack.
            data.CopyTo(work.AsSpan(at*B,data.Length));
        }
        dataEnd=next;
        var fs=ImageTree.Plan(ImageTreeKind.Catalog,catalog.Records);
        Need(fs.PageCount==revision.TreePages,"historical catalog page count");
        ulong low=state.NextOid[index]-(ulong)(fs.PageCount-1);
        var ids=Enumerable.Range(0,fs.PageCount).Select(i=>i==0?RootOid:low+(ulong)(i-1)).ToArray();
        int catalogStart=Tree(fs,ImageTreeKind.Catalog,ids);
        int refs=Tree(ImageTree.Plan(ImageTreeKind.ExtentRef,catalog.Extents),ImageTreeKind.ExtentRef);
        int omap=Map(Prior.Header-1,ids.Select((id,i)=>Mapping(id,catalogStart+i)));
        int volume=Volume(omap,refs,catalog);
        int containerMap=Map(Prior.End-1,[Mapping(SingleChunkLayout.VolumeId,volume)]);
        Need(volume==revision.Header && next==plannedEnd,"unexpected historical slot end");
        if(index==0)RestoreOldCounters(header);
        Compare(state.Disk,first,next-first);
        if(index>=2)
        {
            if(index==2)PrimeRing(state.Disk);
            Space();
            Publish(containerMap,state.NextOid[index]);
            Compare(state.Disk,frame.Data,4);
            Compare(state.Disk,frame.Map,2);
            Compare(state.Disk,frame.Cib,2);
            Compare(state.Disk,frame.Slot,1);
        }
        if(index!=KeyFrames-1)return;

        Compare(state.Disk,0,1);
        Need(NextObjectId==U64(state.Key,68) && Modified==U64(state.Key,76) && rootChanged==U64(state.Key,84) &&
            U64(header,224)==U64(state.Key,108) && U64(header,232)==U64(state.Key,116),
            "volume counters disagree with receipt");
        frames=frames[1..]; // Drop the template-only predecessor.
        VerifyFrames(state.Disk,Generation,Generation-2);
        // Keep invisible stale bytes verbatim, without ever adopting their
        // addresses. A real successor gets its own disjoint private work copy.
        work=seed=state.Disk;
    }

    void Compare(byte[] disk,int at,int count)=>Need(work.AsSpan(at*B,count*B)
        .SequenceEqual(disk.AsSpan(at*B,count*B)),"noncanonical historical main or checkpoint bytes");
}

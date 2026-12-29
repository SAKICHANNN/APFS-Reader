namespace Apfs.Reader.Transactions;

internal sealed partial class ChunkVolume
{
    // Read-only reconstruction for authenticated publications after the
    // first slot reuse. Never accept a caller-provided ISource or disk path.
    internal static ChunkVolume FromAnchor(ReopenSource source,ReopenReceipt proof,string trustedKey,
        ReopenSource.ChunkRevision[] revisions,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var key=ParseKey(trustedKey,proof.Xid,proof.Bytes,proof.Sha256)??
            throw new InvalidDataException("请核对多块组卷的接续凭据和成品摘要。");
        const int slots=ChunkLayout.VolumeSlots;
        Need(revisions.Length==slots,"incomplete multi-chunk history");
        var g=ChunkLayout.For((int)(proof.Bytes>>20));
        ulong created=source.Catalog.Root.Inode!.Created.Word;
        var id=new Identity(g,proof.ContainerId,proof.VolumeId,proof.Label,created);
        var frames=new ChunkFrame[KeyFrames];
        for(int i=0;i<frames.Length;i++)
        {
            int xid=proof.Xid-(KeyFrames-1-i);
            int start=xid==1?g.Catalog:g.VolumeStart(xid);
            frames[i]=new(xid,start,start+Width(key,i));
        }

        using var blank=ChunkPageView.Blank(g,id.Container,id.Volume,id.Label,created);
        var disk=blank.Overlay(new Dictionary<int,byte[]>(),[source.ChunkBacking(proof)]);
        try
        {
            // Static initial objects and the unassigned tail must still be
            // canonical. Stale bytes inside previously written areas remain
            // covered by the receipt, never accepted as allocation metadata.
            for(int i=g.Catalog;i<g.First;i++)
                Need(blank.Page(i).AsSpan().SequenceEqual(disk.Page(i)),"altered initial objects");
            for(int i=g.First+slots*g.VolumeWidth;i<g.Blocks;i++)
            {
                if(i%256==0)cancel.ThrowIfCancellationRequested();
                Need(!disk.Page(i).AsSpan().ContainsAnyExcept((byte)0),"nonzero reserved tail");
            }
            var zero=disk.Page(0);
            ulong oid=U64(zero,88),seals=U64(zero,984);
            Need(oid==U64(key,92) && seals==U64(key,100),"wrong clean counters");
            // Walk the virtual node counter backwards over all six catalog
            // trees. Only the non-root nodes use new IDs.
            for(int i=slots-1;i>=0;i--)
            {
                int n=revisions[i].TreePages;
                Need(n is >=1 and <=1552 && oid>=1030UL+(ulong)(n-1),"impossible OID history");
                oid-=(ulong)(n-1);
            }
            ulong earlier=(ulong)(proof.Xid-slots-1);
            Need(oid-1030<=earlier*1551,"old OID baseline");
            // The canonical blank has zero CKSUM_SET. The first increment
            // belongs to XID 2. Every later revision seals the main metadata,
            // CIBs, four ephemeral objects, map, checkpoint and clean NX.
            ulong min=earlier*(ulong)(14+g.Cibs)+(oid-1030),max=earlier*(ulong)(1552+7+g.Cibs);
            var catalogs=new ChunkCatalog[slots];
            Main? previous=null;
            for(int i=0;i<slots;i++)
            {
                cancel.ThrowIfCancellationRequested();
                var revision=revisions[i];
                var frame=frames[KeyFrames-slots+i];
                Need(frame.End==revision.Header+3,"main range differs from receipt");
                var state=catalogs[i]=i==0?ChunkCatalog.RestoreFirst(g,frame.Xid,created,revision):
                    ChunkCatalog.Build(g,frame.Xid,created,revision.Modified,catalogs[i-1],revision.Rows);
                Need(state.NextObjectId==revision.Next && state.RootChanged==revision.RootChanged,
                    "anchored IDs or root changed");
                // Reproduce every object using the canonical blank or the
                // preceding reconstruction, never a template copied from disk.
                byte[] Copy(int at)=>previous==null?blank.Page(at):(byte[])previous.Objects[at].Clone();
                var main=EncodeMain(g,state,previous?.End??g.First,Copy,oid,cancel);
                Need(main.End==frame.End && main.NextOid-oid==(ulong)(revision.TreePages-1),
                    "rewritten main slot bounds or OID increment");
                oid=main.NextOid;
                int header=main.End-3;
                if(i==0)RestoreCounters(g,frames,state,main.Objects[header],disk.Page(header));
                foreach(var (at,page) in main.Objects)
                {
                    cancel.ThrowIfCancellationRequested();
                    Need(page.AsSpan().SequenceEqual(disk.Page(at)),"noncanonical historical metadata");
                }
                foreach(var extent in state.Extents)
                {
                    int tail=(int)(extent.Length%B);
                    if(tail==0)continue;
                    int page=extent.Block+checked((int)(extent.Length/B));
                    Need(!disk.Page(page).AsSpan(tail).ContainsAnyExcept((byte)0),"historical stream padding");
                }
                ulong added=(ulong)(main.Objects.Count+g.Cibs+7);
                Need(seals>=added,"checksum counter underflow");
                seals-=added;
                previous=main;
            }
            Need(seals>=min && seals<=max && oid==U64(key,92),"historical checksum or OID baseline");
            var current=catalogs[^1];
            var latest=disk.Page(frames[^1].End-3);
            Need(current.NextObjectId==U64(key,68) && current.Modified==U64(key,76) &&
                current.RootChanged==U64(key,84) && U64(latest,224)==U64(key,108) &&
                U64(latest,232)==U64(key,116),"volume counters disagree with the publication");
            // The regular constructor independently regenerates the live
            // allocation pages and ring and re-parses all three catalogs.
            return new(id,frames,catalogs[^ChunkLayout.Retained..],null,disk,ChunkReadMode.Full,cancel);
        }
        catch{disk.Dispose();throw;}
    }

    // Only counters and timestamps older than the six intact main slots
    // can be missing. Require conservation and bound every unknown increment.
    static void RestoreCounters(ChunkLayout g,ChunkFrame[] frames,ChunkCatalog state,byte[] page,byte[] stored)
    {
        const int first=KeyFrames-ChunkLayout.VolumeSlots;
        ulong low=4,high=4; // initial volume released four of its five blocks
        ulong unknown=(ulong)Math.Max(0,frames[0].Xid-2);
        low+=4*unknown;
        high+=unknown*(ulong)(g.VolumeWidth-3);
        for(int i=0;i<first;i++)
        {
            var f=frames[i];
            if(f.Xid==1)continue;
            ulong released=(ulong)(f.End-f.Start-3);
            low+=released;
            high+=released;
        }
        ulong allocated=U64(stored,224),freed=U64(stored,232);
        Need(low<=freed && freed<=high && allocated>=freed && allocated-freed==U64(page,88),
            "historical volume allocation counters");
        Put(page,224,allocated);
        Put(page,232,freed);
        ulong upper=state.Modified+1;
        for(int i=1;i<8 && i<state.Xid-1;i++)
        {
            int at=320+48*i;
            ulong stamp=U64(stored,at+32);
            Need(stamp>state.Created && stamp<=upper,"historical publication times");
            "APFS Reader"u8.CopyTo(page.AsSpan(at));
            Put(page,at+32,stamp);
            Put(page,at+40,(ulong)(state.Xid-i));
            upper=stamp;
        }
        Seal(page);
    }
}

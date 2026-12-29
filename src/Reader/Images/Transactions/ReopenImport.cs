using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Reader;
using Apfs.Mount;

#if REOPEN_IMPORT_FIXTURE
// Compile the identical low-level writer into the tests for fault injection.
// In Reader it is file-local and can only be called through the lease below.
using Apfs.Reader.Transactions;
using ImportGuard=Apfs.Tests.ImportFixtureGuard;
namespace Apfs.Tests;
internal static class ReopenImportFixture
#else
using ImportGuard=Apfs.Reader.WorkspaceFileGuard;
namespace Apfs.Reader.Transactions;

internal sealed partial class ReopenSource
{
    // Before the dispatcher exists. The caller exclusively holds the new
    // blank session and CreateNew journal, and must discard the attempted
    // workspace on any error. No source byte is ever written in place.
    internal WorkspaceReceipt ImportInto(Session blank,WorkspaceFileGuard guard,WorkspaceLog log,
        CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed,this);
        Need(!reviewOnly,"offline review cannot import a workspace");
        if(blank.Device!=null || blank.Failed || blank.Mount!=null || blank.Catalog is not {} tree ||
            blank.Active is not {} view || blank.Layout.Count!=1 || view.Partition.Start!=0 ||
            view.Partition.Length!=proof.Bytes || blank.ImageFileBytes!=proof.Bytes || tree.Capacity!=proof.Bytes ||
            view.Container.Latest.Xid!=1 || view.Selection.Checkpoint.Xid!=1 || view.Selection.Volumes.Count!=1 ||
            tree.Volume.Xid!=1 || tree.Root.Children.Count!=0 || tree.Volume.Name!=proof.Label ||
            new HashSet<Guid>{Guid.Empty,proof.ContainerId,proof.VolumeId,view.Container.Uuid,tree.Volume.Uuid}.Count!=5)
            throw new InvalidDataException("APFS reopen: expected an independent blank with identical label and size.");
        WorkspaceProjection.Healthy(tree,1);
        var allocation=tree.SpaceReview;
        string identity=blank.WorkspaceIdentity(cancel);
        ReopenImport.CheckNew(log,guard,identity);
        int budget=ChunkActiveImage.Supports(proof.Bytes)?
            ChunkActiveImage.Blank(blank,cancel).Layout.PayloadPages:
            VolumeTransaction.PayloadPages(ActiveImage.Blank(blank).MiB);

        void Current()
        {
            cancel.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed,this);
            Need(blank.Active==view && blank.Catalog==tree && !blank.Failed && blank.Mount==null &&
                ReferenceEquals(tree.SpaceReview,allocation),"blank session changed during import");
            Healthy();
        }
        void BeforeSeal()
        {
            Current();
            // No source providers run after this check. Both hashes cover
            // the entire held files, including free space and retained history.
            Verify(cancel);
            Need(identity==blank.WorkspaceIdentity(cancel),"blank workspace binding changed");
            Current();
        }

        Current();
        Verify(cancel);
        Current();
        return ReopenImport.ImportVerified(tree,identity,log,guard,budget,entries,BeforeSeal,Current,cancel);
    }
}

file static class ReopenImport
#endif
{
    const int Page=WorkspaceData.Page,Block=4096;
    const ulong First=WorkspaceTree.FirstNew;
    static void Need(bool ok,string why)
    {
        if(!ok)throw new InvalidDataException("APFS workspace import: "+why);
    }

    static ulong Time(ulong nanos)
    {
        Need(nanos is >0 and <=long.MaxValue && nanos%100==0,"timestamp cannot round-trip through FILETIME");
        return (ulong)DateTime.UnixEpoch.ToFileTimeUtc()+nanos/100;
    }

    // Resolve all IDs before assigning parents. Source IDs may be sparse,
    // and an older child can have moved into a newer folder. The new log
    // uses dense keys, independent of the source image's inode allocator.
    static (ChunkItem[] Rows,WorkspaceManifest Manifest,int Metadata,long Total) Plan(
        WorkspaceTree empty,BlankVolumeAdmission policy,IReadOnlyList<ChunkItem> entries,CancellationToken cancel)
    {
        // Choose the page-table format from the validated blank geometry.
        // This does not grant a review-only lease permission to import.
        int mib=checked((int)(empty.Catalog.Capacity>>20));
        int maxBlocks=mib<=128?WorkspaceData.LegacyBlocks:ChunkAdmission.ImportBlocks(ChunkLayout.For(mib));
        int count=entries.Count;
        Need(count is >=0 and <=BlankVolumeAdmission.MaxItems,"entry count");
        var unique=new SortedDictionary<ulong,ChunkItem>();
        for(int i=0;i<count;i++)
        {
            cancel.ThrowIfCancellationRequested();
            var item=entries[i];
            Need(item!=null && item.Id is >=16 and <((1UL<<60)-1) && unique.TryAdd(item.Id,item),"invalid or duplicate ID");
        }
        var rows=unique.Values.ToArray();
        var keys=new Dictionary<ulong,ulong>{{2,1}};
        for(int i=0;i<count;i++)keys.Add(rows[i].Id,First+(ulong)i);
        var siblings=new Dictionary<ulong,HashSet<string>>();
        var names=new WorkspaceName[count];
        var contents=new WorkspaceContent[count];
        long metadata=WorkspaceManifest.Envelope,pages=2; // Existing header plus one commit seal.
        for(int i=0;i<count;i++)
        {
            cancel.ThrowIfCancellationRequested();
            var row=rows[i];
            bool folder=row.Read==null;
            Need(keys.TryGetValue(row.Parent,out ulong parent),"missing parent");
            if(!siblings.TryGetValue(parent,out var set))siblings.Add(parent,set=new(StringComparer.OrdinalIgnoreCase));
            Need(row.Name is {Length:>0 and <=BlankVolumeAdmission.FixedNameLength} && WorkspaceManifest.ValidName(row.Name) &&
                set.Add(row.Name),"invalid or ambiguous name");
            if(parent==1)empty.Destination("\\"+row.Name); // Also rejects reserved Windows root folders.
            Need(row.Length>=0 && row.Length<=(long)Page*maxBlocks && (!folder || row.Length==0),
                "invalid length or file block limit");
            ulong key=keys[row.Id];
            names[i]=new(key,parent,row.Name,folder,false);
            contents[i]=new(key,folder?WorkspaceTree.Directory:WorkspaceTree.Archive,
                Time(row.Created),Time(row.Accessed),Time(row.Modified),Time(row.Changed),
                folder?null:new WorkspaceData(row.Length,0,[]));
            int full=(int)(row.Length/Page),tail=(int)(row.Length%Page);
            pages+=full*WorkspaceData.LogPages(Page)+(tail==0?0:WorkspaceData.LogPages(tail));
            metadata+=WorkspaceManifest.SizeOf(names[i])+
                (folder?WorkspaceManifest.ContentBytes:WorkspaceManifest.FileSize(full+(tail==0?0:1)));
            Need(metadata<=WorkspaceManifest.Limit,"manifest exceeds 16 MiB");
        }
        var manifest=new WorkspaceManifest(First+(ulong)count,names,contents);
        policy.Check(manifest);
        return (rows,manifest,(int)metadata,(pages+(metadata+4071)/4072)*Block);
    }

    internal static void CheckNew(WorkspaceLog log,ImportGuard guard,string verifiedSourceId)
    {
        Need(guard.PartialPath.Length==0 && guard.Stream.CanWrite && log.Owns(guard.Stream) &&
            !log.Faulted && log.Generation==0 && log.RecoveredTailBytes==0 && log.FileBytes==Block &&
            guard.Stream.Length==Block && log.SourceIdentity.Equals(verifiedSourceId,StringComparison.OrdinalIgnoreCase),
            "expected a matching, exclusive, header-only workspace");
    }

    internal static WorkspaceReceipt ImportVerified(Catalog blank,string verifiedSourceId,WorkspaceLog log,
        ImportGuard guard,int pageBudget,IReadOnlyList<ChunkItem> entries,
        Action beforeSeal,Action afterReplay,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        CheckNew(log,guard,verifiedSourceId);
        WorkspaceProjection.Healthy(blank,1);
        int mib=checked((int)(blank.Capacity>>20));
        Need(blank.Root.Children.Count==0 && blank.Capacity==(long)mib<<20 && pageBudget>0 &&
            pageBudget<=(mib<=128?VolumeTransaction.PayloadPages(mib):ChunkLayout.For(mib).PayloadPages),
            "not a supported blank or incorrect page budget");
        log.VerifyCommitted(cancel);
        var empty=new WorkspaceTree(blank,log,guard.AvailableBytes,cancel);
        var policy=new BlankVolumeAdmission(pageBudget);
        empty.Bind(policy);
        var (rows,manifest,size,total)=Plan(empty,policy,entries,cancel);
        long written=Block;
        void Current()
        {
            cancel.ThrowIfCancellationRequested();
            Need(!blank.Faulted && !log.Faulted && log.Generation==0 && log.FileBytes==written &&
                guard.Stream.Length==written,"workspace or source changed");
        }
        void Room()=>Session.CheckWorkspaceRoom(guard.AvailableBytes(),total-written);
        Current();
        Room();
        log.StartFingerprint(cancel);
        var buffer=new byte[Page];
        var check=new byte[Page];
        try
        {
            for(int i=0;i<rows.Length;i++)
            {
                var row=rows[i];
                if(row.Length==0)continue;
                var blocks=new SortedDictionary<long,WorkspaceChunk>();
                for(long at=0;at<row.Length;at+=Page)
                {
                    Current();
                    var part=buffer.AsSpan(0,(int)Math.Min(Page,row.Length-at));
                    part.Clear();
                    Need(row.Read!(at,part)==part.Length,"short source read");
                    Current();
                    Room();
                    var chunk=log.Append(part);
                    Need(chunk.Offset==written && chunk.Length==part.Length,"unexpected block position or length");
                    written+=WorkspaceData.LogPages(part.Length)*Block;
                    blocks.Add(at/Page,chunk);
                }
                manifest.Contents[i]=manifest.Contents[i] with{Data=new WorkspaceData(row.Length,0,blocks)};
            }

            // Re-read every pinned source range and the still-unpublished
            // blocks. A short or unstable provider must never yield a seal.
            for(int i=0;i<rows.Length;i++)
            {
                if(manifest.Contents[i].Data is not {} data)continue;
                foreach(var (number,chunk) in data.PageIndex)
                {
                    Current();
                    var part=buffer.AsSpan(0,chunk.Length);
                    part.Fill(0xff);
                    Need(rows[i].Read!(number*Page,part)==part.Length,"short verification read");
                    Current();
                    var saved=check.AsSpan(0,chunk.Length);
                    log.Read(chunk,saved);
                    Need(part.SequenceEqual(saved),"source content changed");
                }
            }
            byte[] encoded=manifest.Encode();
            Need(encoded.Length==size && written+((size+4071)/4072+1L)*Block==total,"incorrect storage estimate");
            beforeSeal();
            blank.Verify(true,cancel);
            WorkspaceProjection.Healthy(blank,1);
            Current();
            Room();
            log.Commit(encoded);
            Need(log.Generation==1 && log.FileBytes==total && encoded.AsSpan().SequenceEqual(log.Metadata),
                "publication mismatch");
            log.VerifyCommitted(cancel);
            var replay=new WorkspaceTree(blank,log,guard.AvailableBytes,cancel);
            replay.Bind(policy);
            Verify(replay,manifest,buffer,cancel);
            var digest=log.Fingerprint??throw new InvalidDataException("Incomplete workspace fingerprint.");
            var receipt=WorkspaceReceipt.Capture(log,guard.Stream,verifiedSourceId,digest,cancel);
            blank.Verify(true,cancel);
            WorkspaceProjection.Healthy(blank,1);
            Need(receipt.Generation==1 && receipt.Bytes==total && receipt.Sha256==log.Fingerprint,
                "changed workspace receipt");
            afterReplay();
            cancel.ThrowIfCancellationRequested();
            return receipt;
        }
        catch
        {
            log.AbortIfAppended(Block);
            throw;
        }
        finally{Array.Clear(buffer);Array.Clear(check);}
    }

    static void Verify(WorkspaceTree tree,WorkspaceManifest manifest,byte[] buffer,CancellationToken cancel)
    {
        var queue=new Queue<WorkspaceTree.Node>();
        queue.Enqueue(tree.Root);
        int count=0;
        while(queue.TryDequeue(out var parent))
        {
            foreach(var node in parent.Children!.Values)
            {
                cancel.ThrowIfCancellationRequested();
                int i=checked((int)(node.Key-First));
                var name=manifest.Names[i];
                var expected=manifest.Contents[i];
                Need(node.Key==name.Key && node.Parent==parent && parent.Key==name.Parent && node.Name==name.Name &&
                    node.Folder==name.Folder && node.Body.Source==null && node.Body.Links==1 &&
                    node.Info with{Data=null}==expected with{Data=null},"replayed metadata mismatch");
                count++;
                if(node.Folder){queue.Enqueue(node);continue;}
                var data=expected.Data!;
                Need(node.Length==data.Length && node.Info.Data is {SourceLimit:0} actual &&
                    actual.PageIndex.SequenceEqual(data.PageIndex),"replayed page table mismatch");
                foreach(var (number,chunk) in data.PageIndex)
                {
                    cancel.ThrowIfCancellationRequested();
                    var part=buffer.AsSpan(0,chunk.Length);
                    Need(tree.Read(node,number*Page,part)==part.Length &&
                        Convert.ToHexString(SHA256.HashData(part))==chunk.Sha256,"replayed data mismatch");
                }
            }
        }
        Need(count==manifest.Names.Length,"replayed entry count mismatch");
    }
}

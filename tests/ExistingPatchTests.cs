using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Tests;

internal static partial class Suite
{
    // The generated body is sparse in memory only. Its APFS mapping is
    // fully allocated. No sampled image is ever applied to a sink.
    static void LargeExistingPatch()
    {
        const long length=(9L<<30)+37,offset=(4L<<30)-5;
        const int block=4096;
        int pages=(int)((length+block-1)/block);
        int reads=0;
        int Read(long at,Span<byte> part)
        {
            reads++;
            for(int i=0;i<part.Length;i++)
            {
                long x=at+i;
                part[i]=(byte)(x*19+(x>>27)*7+91);
            }
            return part.Length;
        }
        using var seed=ChunkVolume.Create(65536,Guid.NewGuid(),Guid.NewGuid(),"Video",ExistingStamp-10000);
        using var initial=seed.Next(ExistingStamp,
            [new(16,2,"clip.bin",length,Read,ExistingStamp,ExistingStamp,ExistingStamp,ExistingStamp)],ChunkReadMode.Sample);
        var before=ExistingVolume.InspectGenerated(initial.View);
        Require(before.DataPages==pages && before.References.Records.Length==1,"large input run");
        var bytes=ExistingBody(33,8198);
        reads=0;
        long start=GC.GetAllocatedBytesForCurrentThread();
        var change=ExistingVolume.Revision.Patch(before,16,offset,bytes,ExistingStamp+1000);
        long used=GC.GetAllocatedBytesForCurrentThread()-start;
        Require(used<1<<20 && reads<=8 && change.RetiredBlocks==4 && change.PayloadPages.Length==4,
            "bounded four-page write across 4 GiB");
        var expected=bytes.ToArray();
        Array.Clear(bytes);
        var after=new Publication(change).Verified;
        Require(after.DataPages==pages && after.References.Records.Length==3,"split retained prefix and suffix");
        var file=after.View.Find("clip.bin")!;
        var old=before.View.Find("clip.bin")!;
        Require(file.Length==length && old.Length==length,"64-bit file length");
        foreach(long at in new[]{0L,offset-65,offset+201,offset+8191,(8L<<30)-17,length-17})
        {
            int n=(int)Math.Min(16384,length-at);
            var body=new byte[n];
            var observed=new byte[n];
            Read(at,body);
            before.View.Read(old,at,observed);
            Require(observed.SequenceEqual(body),"old range unchanged");
            int first=(int)Math.Clamp(offset-at,0,n),end=(int)Math.Clamp(offset+expected.Length-at,0,n);
            if(first<end)expected.AsSpan((int)(at+first-offset),end-first).CopyTo(body.AsSpan(first));
            after.View.Read(file,at,observed);
            Require(observed.SequenceEqual(body),"partial overwrite window");
        }
        var same=ExistingVolume.Revision.Patch(after,16,offset,expected,ExistingStamp+2000);
        Require(same.RetiredBlocks==0 && same.PayloadPages.Length==0,"no duplicate write of equal bytes");
        var tail=ExistingVolume.Revision.Patch(after,16,length-1,[0xab],ExistingStamp+2000);
        var last=new Publication(tail).Verified;
        var page=new byte[block];
        last.CopyTo((long)tail.PayloadPages.Single()*block,page);
        Require(page[36]==0xab && !page.AsSpan(37).ContainsAnyExcept((byte)0),"clean partial page at EOF");
        foreach(long invalid in new[]{-1L,length-1,length,long.MaxValue})
            Reject<InvalidDataException>(()=>ExistingVolume.Revision.Patch(after,16,invalid,[1,2],ExistingStamp+2000),
                "outside large file");
        Reject<InvalidDataException>(()=>ExistingVolume.Revision.Patch(after,16,offset,[],ExistingStamp+2000),
            "empty patch");
        Reject<OperationCanceledException>(()=>ExistingVolume.Revision.Patch(after,16,offset,[2],ExistingStamp+2000,new(true)),
            "cancel large patch");
        start=GC.GetAllocatedBytesForCurrentThread();
        var drop=ExistingVolume.Revision.Delete(last,new(16,2,"clip.bin"),ExistingStamp+3000);
        long cost=GC.GetAllocatedBytesForCurrentThread()-start;
        Require(drop.RetiredBlocks==pages && cost<1<<20,"bounded retirement planning");
        var empty=new Publication(drop).Verified;
        Require(empty.DataPages==0 && empty.DeferredPages>=pages && last.View.Find("clip.bin")!.Length==length,
            "deferred large-file deletion");
        Console.WriteLine($"PATCH  {length} bytes, planned write {used} bytes, planned removal {cost} bytes");
    }

    static void PatchExisting(byte[] original)
    {
        const int B=4096;
        string[] aliases=["dir/file","hardlink"];
        var body=ExistingBody(13,637*B+173);
        var populated=new Publication(new ExistingVolume.Revision(new ExistingVolume(original),20,body,ExistingStamp));
        var view=populated.Verified;
        var pages=populated.Pages(PublicationStage.Payload);
        Require(pages.Length==638 && view.FreePages<638,"payload larger than remaining capacity");
        Reject<InvalidDataException>(()=>new ExistingVolume.Revision(view,20,new byte[body.Length],ExistingStamp+1000),
            "a complete rewrite would displace live data");

        int[] Addresses(ExistingVolume volume)=>volume.Catalog.Records
            .Where(r=>ExistingKey(r)==0x8000000000000014)
            .OrderBy(r=>ReadUInt64LittleEndian(r.Key.AsSpan(8)))
            .SelectMany(r=>Enumerable.Range((int)ReadUInt64LittleEndian(r.Value.AsSpan(8)),
                (int)(ReadUInt64LittleEndian(r.Value)/B))).ToArray();
        void Patch(byte[] next,params int[] changed)
        {
            ulong xid=view.Checkpoint.Xid+1;
            var old=Addresses(view);
            var plan=new ExistingVolume.Revision(view,20,next,ExistingStamp+xid*1000);
            var fresh=plan.PayloadPages;
            var retired=changed.Where(i=>i<old.Length).Select(i=>old[i]).Order().ToArray();
            Require(plan.RetiredData.SequenceEqual(retired) && fresh.All(view.Available) &&
                fresh.Length==changed.Count(i=>i*B<next.Length),"rewrite only changed payload pages");
            var frame=new Publication(plan);
            var after=Addresses(frame.Verified);
            Require(after.Length==(next.Length+B-1)/B && after.Distinct().Count()==after.Length &&
                after.Select((p,i)=>changed.Contains(i)?fresh.Contains(p):p==old[i]).All(x=>x),
                "unchanged logical pages retain the same physical address");
            var image=frame.Snapshot(PublicationStage.Clean);
            // The file reader may request any alignment, including slices
            // crossing a changed page, a retained page and a hole in the map.
            var window=new byte[2*B+71];
            foreach(int page in frame.Pages(PublicationStage.Payload).Concat(frame.Pages(PublicationStage.Checkpoint))
                .Append(0).Append(view.BlockCount-1))
            {
                int at=Math.Max(0,page*B-17);
                var part=window.AsSpan(0,Math.Min(window.Length,image.Length-at));
                frame.Verified.CopyTo(at,part);
                Require(part.SequenceEqual(image.AsSpan(at,part.Length)),"unaligned read across page boundaries");
                part.Fill(0xad);
            }
            frame.Verified.CopyTo(image.Length,Span<byte>.Empty);
            Require(frame.Verified.Digest==Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image)),
                "ranged digest covers all bytes");
            if(next.Length%B!=0)
                Require(!image.AsSpan(after[^1]*B+next.Length%B,B-next.Length%B).ContainsAnyExcept((byte)0),
                    "no stale bytes beyond EOF");
            PublishedHistory(image,xid,new(){{xid-1,body},{xid,next}},aliases);
            view=frame.Verified;
            image.AsSpan().Clear();
            Require(Contents(view.View,"dir/file").SequenceEqual(next),"snapshot is never shared with the caller");
            body=next;
        }

        var middle=body.ToArray();
        middle[301*B+18]^=1;
        Patch(middle,301);
        Patch(middle.ToArray());
        var across=middle.ToArray();
        across[302*B-1]^=1;
        across[302*B]^=1;
        Patch(across,301,302);
        Patch(across[..(636*B+40)],636,637);
        Array.Clear(across,636*B+40,across.Length-(636*B+40));
        Patch(across,637);
        Patch(across[..(636*B)],636,637);
        var ends=body.ToArray();
        ends[0]^=1;ends[^1]^=1;
        Patch(ends,0,635);
    }
}

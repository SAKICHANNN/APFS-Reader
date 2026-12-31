using Apfs.Reader.Transactions;
using static System.Buffers.Binary.BinaryPrimitives;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Tests;

internal static partial class Suite
{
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

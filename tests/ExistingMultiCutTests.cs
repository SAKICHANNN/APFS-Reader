using Apfs.Core;
using Apfs.Reader.Transactions;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void MultiChunkCuts()
    {
        const int b=4096;
        const ulong time=ExistingStamp+8000;
        var g=ChunkLayout.For(192);
        var source=ChunkVolume.Create(g.MiB,Guid.NewGuid(),Guid.NewGuid(),"Interrupted",ExistingStamp-10000);
        var original=ExistingBody(7,9001);
        int Read(long at,Span<byte> part)
        {
            original.AsSpan((int)at,part.Length).CopyTo(part);
            return part.Length;
        }
        try
        {
            for(int i=2;i<=7;i++)
            {
                var next=source.Next(ExistingStamp+(ulong)i*1000,
                    [new(16,2,"clip",original.Length,Read,ExistingStamp,ExistingStamp,ExistingStamp,ExistingStamp)]);
                source.Dispose();
                source=next;
            }
            var basis=source.View;
            var data=ExistingBody(8,9001);
            Publication Build()=>new(new(ExistingVolume.InspectGenerated(basis),16,data,time));
            var change=Build();
            var repeat=Build();
            string expected=change.Verified.Digest;
            Require(change.Pages(PublicationStage.Space).Length==8 && g.VolumeStart(7)>ChunkLayout.ChunkSize,
                "two occupied allocation chunks");
            var persisted=new Dictionary<int,byte[]>();
            int cuts=0,changed=0;
            foreach(var stage in Enum.GetValues<PublicationStage>().Skip(1))
            {
                using var target=change.ViewAt(stage);
                var writes=new List<(int Block,int At,byte[] After)>();
                foreach(int block in change.Pages(stage))
                {
                    if(!persisted.ContainsKey(block))persisted.Add(block,basis.Page(block));
                    var page=new byte[b];
                    target.Read(g.Offset(block),page);
                    for(int at=0;at<b;at+=512)
                        if(!persisted[block].AsSpan(at,512).SequenceEqual(page.AsSpan(at,512)))
                            writes.Add((block,at,page));
                }
                Require(writes.Count>0,"nonempty interrupted stage");
                changed+=writes.Count;
                // Simulate the device writing alternate sectors first,
                // then the rest, with a restart after each subset.
                for(int parity=0;parity<2;parity++)
                {
                    for(int i=parity;i<writes.Count;i+=2)
                    {
                        var (block,at,page)=writes[i];
                        page.AsSpan(at,512).CopyTo(persisted[block].AsSpan(at,512));
                    }
                    using var cut=basis.Overlay(persisted);
                    var restored=repeat.ResumeGenerated(cut);
                    Require(restored.Digest==expected && restored.Checkpoint.Xid==8 &&
                        Contents(restored.View,"clip").SequenceEqual(data),"all bytes after retry at "+stage);
                    cuts++;
                }
            }
            using var final=basis.Overlay(persisted);
            Require(final.Sha256()==expected,"independent sector assembly");
            void RejectPage(int index,byte[] page,string reason)
            {
                using var bad=final.Overlay(new Dictionary<int,byte[]>{{index,page}});
                Reject<InvalidDataException>(()=>repeat.ResumeGenerated(bad),reason);
            }
            int tail=g.Blocks-1;
            var last=final.Page(tail);
            last[^1]^=1;
            RejectPage(tail,last,"unrelated last byte");
            int bitmap=change.Pages(PublicationStage.Space).First(n=>n>=g.Pool && n<g.Catalog &&
                !basis.Page(n).SequenceEqual(final.Page(n)));
            RejectPage(bitmap,basis.Page(bitmap),"older allocation page after newer checkpoint");
            int pageIndex=change.Pages(PublicationStage.Payload)[0];
            var torn=final.Page(pageIndex);
            basis.Page(pageIndex).AsSpan(0,256).CopyTo(torn);
            RejectPage(pageIndex,torn,"unknown payload sector");
            using var other=GeneratedBase(ChunkLayout.For(512));
            Reject<InvalidDataException>(()=>repeat.ResumeGenerated(other),"wrong generated length");
            using var stop=new CancellationTokenSource();
            using var interrupted=final.Overlay(new Dictionary<int,byte[]>(),
                [new(tail,b,(_,part)=>{stop.Cancel();part.Clear();return part.Length;})]);
            Reject<OperationCanceledException>(()=>repeat.ResumeGenerated(interrupted,stop.Token),
                "canceled during comparison of unmodified data");
            Require(stop.IsCancellationRequested && final.Sha256()==expected &&
                Contents(ExistingVolume.InspectGenerated(basis).View,"clip").SequenceEqual(original),
                "all borrowed inputs intact");
            Console.WriteLine($"RETRY  {cuts} restarts, {changed} changed sectors on {g.MiB} MiB");
        }
        finally{source.Dispose();}
    }
}

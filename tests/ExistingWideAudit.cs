using Apfs.Core;
using Apfs.Reader.Transactions;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;
using Stage=Apfs.Reader.Transactions.PublicationStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    // A generated source plus a dictionary of written pages. This test
    // never creates an image file, touches a mount or allocates 16 GiB.
    public static void ExistingWideAudit()
    {
        int before=count;
        const int mib=16384;
        var data=ExistingBody(9,190017);
        int Read(long at,Span<byte> bytes)
        {
            data.AsSpan((int)at,bytes.Length).CopyTo(bytes);
            return bytes.Length;
        }
        var volume=ChunkVolume.Create(mib,Guid.NewGuid(),Guid.NewGuid(),"Wide test",ExistingStamp-10000);
        try
        {
            for(int i=2;i<=7;i++)
            {
                var v=volume.Next(ExistingStamp+(ulong)i*1000,
                    [new(16,2,"clip",data.Length,Read,ExistingStamp,ExistingStamp,ExistingStamp,ExistingStamp)]);
                volume.Dispose();
                volume=v;
            }
            var model=ExistingVolume.InspectGenerated(volume.View);
            var g=volume.Layout;
            var expected=data.ToArray();
            const int at=65535;
            var patch=ExistingBody(13,65541);
            patch.CopyTo(expected,at);
            var plan=new ExistingVolume.Revision(model,16,expected,ExistingStamp+8000);
            var edit=new Publication(plan);
            var payload=edit.Pages(Stage.Payload);
            long old=(long)g.VolumeStart(7)*4096;
            const long band=ExistingVolume.CopyLayout.Unit;
            long fresh=(long)payload.First()*4096;
            Require(old>1L<<33 && fresh>1L<<33 && payload.Length==18 && payload.All(model.Available) &&
                payload.All(x=>(long)x*4096/band==old/band),"replacement in original distant band");
            Require(Contents(model.View,"clip").SequenceEqual(data) &&
                Contents(edit.Verified.View,"clip").SequenceEqual(expected),"retained neighbors and new extent");
            var store=new AuditStore(volume.View);
            var target=store.Start(model);
            Require(store.Checked.Count==mib && store.Written==0,"full opening");
            store.Reset();
            target.Advance(edit);
            long active=store.ReadBytes;
            int prefix=(model.ReservedPages+255)/256;
            long windows=2L*store.Checked.Count<<20;
            Console.WriteLine($"SCAN  prefix={prefix} windows={store.Checked.Count} read={active}");
            Require(Enumerable.Range(0,prefix).All(store.Checked.Contains) && store.Checked.Count<=prefix+12 &&
                active>=windows && active-windows<(16L<<20),"full reserved prefix and bounded readback");
            Require(store.Updated.Keys.All(x=>store.Checked.Contains(x/256)) &&
                payload.All(store.Updated.ContainsKey),"verified transfer addresses");
            Require(!store.Updated.ContainsKey(0) &&
                !store.Updated.ContainsKey((int)((fresh&uint.MaxValue)/4096)),"no wrapping or early primary");
            foreach(int i in new[]{4,5,6,7})
                Require(store.Checked.Contains(g.VolumeStart(i)/256),"held distant generation checked");
            store.Reset();
            target.Inspect(edit.Verified);
            Require(store.Written==0 && store.Checked.Contains((int)(fresh>>20)) &&
                store.Checked.Contains((int)(old>>20)),"readback of both high extents");

            // A second checkpoint must see the first overlay and the
            // original source at different addresses in the same band.
            expected[at+1024]^=0x5a;
            var again=new Publication(new(edit.Verified,16,expected,ExistingStamp+9000));
            var next=again.Pages(Stage.Payload).Single();
            Require((long)next*4096/band==old/band && edit.Verified.Available(next) &&
                !payload.Contains(next),"second revision cannot reuse retained data");
            target.Advance(again);
            Require(store.Updated.ContainsKey(next) && Contents(again.Verified.View,"clip").SequenceEqual(expected),
                "successive high write");
            store.Reset();
            target.Finish(again.Verified);
            Require(store.Checked.Count==mib && store.Written==4096,"primary last after full drain");
            store.Reset();
            target.VerifyFinished(again.Verified);
            Require(store.Checked.Count==mib && store.Written==0,"all windows reread at release");
            Console.WriteLine($"WIDE  {old} {fresh} {(long)next*4096} active-read={active}");

            foreach(long bad in new[]{(long)g.VolumeStart(5)*4096+73,old+at,fresh+17})
            {
                var broken=new AuditStore(volume.View);
                var fault=broken.Start(model);
                broken.Reset();
                broken.Flip=bad;
                Reject<InvalidDataException>(()=>fault.Advance(edit),"distant byte mismatch");
                Require(broken.Written==0 && !broken.Updated.Any(),"detect fault before transfer");
                broken.Flip=-1;
                Reject<InvalidDataException>(()=>fault.Advance(edit),"failed target stays closed");
            }
            var torn=new AuditStore(volume.View){DamagePayload=true};
            var failed=torn.Start(model);
            torn.Reset();
            Reject<InvalidDataException>(()=>failed.Advance(edit),"distant payload readback mismatch");
            Require(payload.All(torn.Updated.ContainsKey) && !torn.Updated.ContainsKey(0) &&
                edit.Pages(Stage.Objects).All(x=>!torn.Updated.ContainsKey(x)),"no metadata after damaged payload");
            Reject<InvalidDataException>(()=>failed.Finish(model),"cannot finalize a partial write");
            Require(Contents(model.View,"clip").SequenceEqual(data),"unchanged input");
        }
        finally{volume.Dispose();}
        Console.WriteLine($"PASS  {count-before} high-offset transfer checks");
    }
}

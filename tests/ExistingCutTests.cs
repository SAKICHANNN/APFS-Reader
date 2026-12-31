using Apfs.Core;
using Apfs.Reader.Transactions;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void ExistingCutTests()
    {
        const int B=4096;
        int start=count,reboots=0,torn=0,advanced=0,warnings=0;
        foreach(bool fold in new[]{false,true})
        {
            var image=ExistingFixture(fold);
            using var file=new BufferSource(image);
            var previous=Contents(Open(file),"hardlink");
            for(int i=5;i<=21;i++)
            {
                var body=ExistingBody(i,i is 14 or 21?5121:4097);
                ulong stamp=ExistingStamp+1000*(ulong)i;
                var source=new ExistingVolume(image);
                var change=new Publication(new(source,20,body,stamp));
                var next=change.Snapshot(PublicationStage.Clean);
                if(i is 5 or 14 or 17 or 21)Exercise();
                previous=body;
                image=next;

                void Exercise()
                {
                    int nx=change.Pages(PublicationStage.Checkpoint).Single();
                    byte[] before=image;
                    // Simulate a fresh process rebuilding the identical plan.
                    var repeat=new Publication(new(new ExistingVolume(image),20,body,stamp));
                    foreach(var stage in Enum.GetValues<PublicationStage>().Skip(1))
                    {
                        byte[] after=change.Snapshot(stage);
                        var changed=new List<int>();
                        foreach(int block in change.Pages(stage))
                            for(int pos=block*B;pos<(block+1)*B;pos+=512)
                                if(!before.AsSpan(pos,512).SequenceEqual(after.AsSpan(pos,512)))changed.Add(pos);
                        byte[] crash=before.ToArray();
                        void Persist(int at)=>after.AsSpan(at,512).CopyTo(crash.AsSpan(at));
                        void Reboot()
                        {
                            reboots++;
                            bool published=stage>=PublicationStage.Checkpoint &&
                                crash.AsSpan(nx*B,B).SequenceEqual(next.AsSpan(nx*B,B));
                            using var data=new BufferSource(crash);
                            bool partialPrimary=!crash.AsSpan(0,B).SequenceEqual(image.AsSpan(0,B)) &&
                                !crash.AsSpan(0,B).SequenceEqual(next.AsSpan(0,B));
                            if(partialPrimary)
                            {
                                torn++;
                                Reject<InvalidDataException>(()=>new Container(data),"reject incomplete block zero");
                            }
                            else
                            {
                                var container=new Container(data);
                                if(!container.Log.IsEmpty)warnings++;
                                if(published)advanced++;
                                var view=container.OpenBest();
                                var tree=view.Read(view.Volumes.Single());
                                var want=published?body:previous;
                                Require(container.Latest.Xid==(ulong)(published?i:i-1) &&
                                    tree.Volume.Xid==container.Latest.Xid && !tree.Faulted &&
                                    view.CheckSpace(tree) is {Complete:true,Consistent:true} &&
                                    Contents(tree,"hardlink").AsSpan().SequenceEqual(want) &&
                                    Contents(tree,"dir/file").AsSpan().SequenceEqual(want),"whole generation at cut");
                            }
                            var recovered=repeat.Resume(crash);
                            Require(recovered.AsSpan().SequenceEqual(next),"exact deterministic resume");
                        }

                        if(stage is PublicationStage.Retired or PublicationStage.Map or
                            PublicationStage.Checkpoint or PublicationStage.Clean)
                        {
                            Require(changed.Count<=12,"bounded descriptor changes");
                            for(int mask=0;mask<(1<<changed.Count);mask++)
                            {
                                foreach(int pos in changed)before.AsSpan(pos,512).CopyTo(crash.AsSpan(pos));
                                for(int j=0;j<changed.Count;j++)if((mask&(1<<j))!=0)Persist(changed[j]);
                                Reboot();
                            }
                        }
                        else
                        {
                            Reboot();
                            foreach(int pos in changed){Persist(pos);Reboot();}
                            before.CopyTo(crash,0);
                            for(int j=changed.Count-1;j>0;j--){Persist(changed[j]);Reboot();}
                        }
                        before=after;
                    }
                    Reject<OperationCanceledException>(()=>repeat.Resume(image,new(true)),"canceled recovery");
                    Reject<InvalidDataException>(()=>repeat.Resume(image.AsSpan(1)),"short stage");
                    var unrelated=next.ToArray();
                    unrelated[^1]^=1;
                    Reject<InvalidDataException>(()=>repeat.Resume(unrelated),"unplanned change in free space");
                    var changedLive=next.ToArray();
                    changedLive[(int)source.Volume.SnapshotTree*B+2]^=1;
                    Reject<InvalidDataException>(()=>repeat.Resume(changedLive),"changed live metadata");
                    var payload=change.Pages(PublicationStage.Payload).First()*B;
                    var outOfOrder=next.ToArray();
                    image.AsSpan(payload,512).CopyTo(outOfOrder.AsSpan(payload));
                    Reject<InvalidDataException>(()=>repeat.Resume(outOfOrder),"missing earlier payload sector");
                    var mixed=next.ToArray();
                    mixed[payload+47]^=1;
                    Reject<InvalidDataException>(()=>repeat.Resume(mixed),"torn data sector");
                    var other=new Publication(new(source,20,ExistingBody(i+1,body.Length),stamp));
                    Reject<InvalidDataException>(()=>other.Resume(next),"different proposed data");
                    Require(change.Snapshot(PublicationStage.Blank).AsSpan().SequenceEqual(image) &&
                        repeat.Snapshot(PublicationStage.Clean).AsSpan().SequenceEqual(next),"no changes on refusal");
                }
            }
        }
        MultiChunkCuts();
        Require(torn>0 && advanced>0 && warnings>0,"observed torn headers, new checkpoints and descriptor warnings");
        Console.WriteLine($"CUTS  reboots={reboots} advanced={advanced} warnings={warnings} tornPrimary={torn}");
        Console.WriteLine($"PASS  {count-start} interrupted existing volume checks");
    }
}

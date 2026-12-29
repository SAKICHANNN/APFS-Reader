using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabVolumeLayoutTests(string root)
    {
        int before=count;
        CycleCases.VolumeLayouts();
        Console.WriteLine($"PASS  {count-before} six-slot volume checks");
    }

    static partial class CycleCases
    {
        internal static void VolumeLayouts()
        {
            foreach(int mib in new[]{-1,0,8,32,63,129,256,int.MaxValue})
                Reject<InvalidDataException>(()=>LabCycle.PayloadPages(mib),"unsupported budget size");
            Reject<InvalidDataException>(()=>LabCycle.StartVolume(LabCycleOrigin.Fixture(64),[]),
                "large mode still requires its own opt-in");
            var small=LabCycleOrigin.Fixture(4);
            Reject<InvalidDataException>(()=>LabCycle.StartVolume(small,[Item(16,2,new string('卷',121),[])]),
                "name beyond metadata bound");
            var deep=Enumerable.Range(0,33).Select(i=>Item(16UL+(ulong)i,i==0?2:15UL+(ulong)i,"d",null)).ToArray();
            Reject<InvalidDataException>(()=>LabCycle.StartVolume(small,deep),"beyond depth 32");
            var empty=LabCycle.StartVolume(small,[],TimeAt(4));
            Require(empty.Next([]).Modified==TimeAt(5),"custom and default continuous times");
            Reject<InvalidDataException>(()=>empty.Next([],TimeAt(3)),"no backdating");
            Reject<InvalidDataException>(()=>empty.Advance(Version(3)),"no switch to positional entries");

            // One page over the advertised budget still fits the old allocator.
            var large=new[]{Item(16,2,"larger",new byte[136*B])};
            Require(LabCycle.Start(small,large).FinalSha256==LabCycle.StartContinuous(small,large).FinalSha256,
                "legacy allocation policy");
            Reject<InvalidDataException>(()=>LabCycle.StartVolume(small,large),"volume budget applies on first use");
            VolumeRun(4,91,136,67);
            VolumeRun(16,91,644,17);
            VolumeRun(64,199,2654,14);
            VolumeRun(128,343,5333,14);
        }

        // Every name is 120 UTF-16 code units and 360 UTF-8 bytes. New
        // objects always get fresh IDs, even when the same name returns.
        static LabCycleRevision[] FullSlot(int kind,int xid,ulong firstId,int budget)
        {
            string prefix=new('卷',119);
            string Name(int i)=>prefix+(char)(0x4e00+i);
            byte[] Body(int pages)
            {
                // Start exactly at the byte ceiling. Later partial pages
                // expose stale tails if slot reuse fails to clear them.
                var data=new byte[pages*B-(xid==2?0:xid)];
                for(int i=0;i<data.Length;i++)data[i]=(byte)(1+(i*17+xid)%251);
                return data;
            }
            if(kind==0)return [Item(firstId,2,Name(0),Body(budget-1),xid)];
            const int depth=31;
            int n=Math.Min(1536,kind==1?(budget+depth)/2:budget);
            var entries=new LabCycleRevision[n];
            if(kind==1)
            {
                // 31 nested directories followed by many sibling files at
                // depth 32. Each file needs at least one independent extent.
                int pages=budget-n;
                for(int i=0;i<n;i++)
                {
                    ulong parent=i==0?2:firstId+(ulong)(Math.Min(i,depth)-1);
                    byte[]? body=i<depth?null:i==depth?Body(pages-(n-depth-1)):[(byte)i];
                    entries[i]=Item(firstId+(ulong)i,parent,Name(i),body,xid);
                }
            }
            else
            {
                // Node-heavy case: as many zero-length files as possible.
                for(int i=0;i<n;i++)
                    entries[i]=Item(firstId+(ulong)i,2,Name(i),i==0 && budget>n?Body(budget-n):[],xid);
            }
            return entries;
        }

        static void RefuseOverBudget(LabCycle plan,int budget)
        {
            string expected=plan.FinalSha256;
            ulong id=plan.NextObjectId;
            Reject<InvalidDataException>(()=>plan.Next([Item(id,2,"x",new byte[(budget-1)*B+1])]),"one extra byte");
            Reject<InvalidDataException>(()=>plan.Next([Item(id,2,"x",new byte[(budget-2)*B-1]),Item(id+1,2,"y",[1])]),
                "round each stream independently");
            var many=Enumerable.Range(0,Math.Min(1536,budget)+1).Select(i=>Item(id+(ulong)i,2,$"f{i}",[])).ToArray();
            Reject<InvalidDataException>(()=>plan.Next(many),"node quota or independent 1536 entry limit");
            Require(Hash(plan.Snapshot(LabCycleStage.Clean))==expected,"failed admission preserves predecessor");
        }

        // Reconstruct the exact main claims expected in the union of all
        // selectable source bitmaps (three views with two deferred runs each).
        static void VolumeClaims(byte[] image,int xid,int first,(int Start,int End)[] runs,bool latest)
        {
            var claims=SourceClaims(image,latest);
            var expected=new bool[claims.Length];
            for(int id=Math.Max(2,xid-(latest?2:4));id<=xid;id++)
            {
                var (start,end)=runs[id];
                Require(!expected.AsSpan(start,end-start).Contains(true),"disjoint live and deferred runs");
                expected.AsSpan(start,end-start).Fill(true);
            }
            Require(claims.AsSpan(first).SequenceEqual(expected.AsSpan(first)),"exact live/deferred bitmap suffix");
        }

        static void VolumeRun(int mib,int first,int budget,int last)
        {
            var origin=mib<=16?LabCycleOrigin.Fixture(mib):LargeOrigin(mib);
            int blocks=mib*256,limit=blocks-Math.Max(16,blocks/100),width=(limit-first)/6;
            Require(LabCycle.PayloadPages(mib)==budget && width==budget+16,"profile page budget");
            var runs=new (int Start,int End)[last+1];
            var rows=new LabCycleRevision[last][];
            rows[0]=[];
            LabCycle? plan=null;
            byte[]? previous=null;
            int maxMetadata=0;
            for(int xid=2;xid<=last;xid++)
            {
                ulong id=plan?.NextObjectId??16;
                int phase=(xid-2)%12;
                // Alternate full and empty, reversing parity after each lap
                // so every slot transitions both ways on successive visits.
                var entries=rows[xid-1]=phase switch
                {
                    0 or 7=>FullSlot(0,xid,id,budget),
                    2 or 9=>FullSlot(1,xid,id,budget),
                    4 or 11=>FullSlot(2,xid,id,budget),
                    _=>[]
                };
                int data=entries.Sum(r=>r.Data is {} body?(body.Length+B-1)/B:0);
                Require(data+entries.Length==(entries.Length==0?0:budget),"exact admission charge");
                if(xid==8)RefuseOverBudget(plan!,budget);
                plan=plan==null?LabCycle.StartVolume(origin,entries):plan.Next(entries);
                previous??=plan.Snapshot(LabCycleStage.Blank);
                int slot=first+(xid-2)%6*width;
                Require(!SourceClaims(previous).AsSpan(slot,width).Contains(true),"entire selected slot previously free");
                var image=plan.Snapshot(LabCycleStage.Clean);
                var (start,end)=runs[xid]=CurrentRun(image);
                int metadata=end-start-data;
                maxMetadata=Math.Max(maxMetadata,metadata);
                Require(plan.Generation==xid && plan.NextObjectId==id+(ulong)entries.Length && start==slot &&
                    end<=slot+width && end<=limit && metadata>=7 && metadata<=entries.Length+14,
                    "slot and actual metadata bound");
                VolumeClaims(image,xid,first,runs,true);
                VolumeClaims(image,xid,first,runs,false);
                Observe(image,rows,xid);
                if(xid==8)
                {
                    Reject<InvalidDataException>(()=>plan.Next([Item(16,2,"old",[])]),"retired ID after wrap");
                    if(mib==4)CheckVolumeBitmap(plan,previous,image,slot);
                }
                if(xid==14)
                {
                    int tail=start*B+entries[0].Data!.Length;
                    Require(previous.AsSpan(tail,xid).ContainsAnyExcept((byte)0) &&
                        !image.AsSpan(tail,xid).ContainsAnyExcept((byte)0),"zero stale bytes on second reuse");
                }
                previous=image;
            }
            Console.WriteLine($"SLOTS  {mib} MiB XID {last}, width {width}, budget {budget}, peak metadata {maxMetadata}");
        }

        static void CheckVolumeBitmap(LabCycle plan,byte[] previous,byte[] image,int slot)
        {
            Require(ReplayPlan(plan,previous).AsSpan().SequenceEqual(image),"all seven slot publication barriers");
            var batches=plan.Plan();
            int priorBitmap=(Rings(previous).Cib+1)*B;
            var damaged=previous.ToArray();
            damaged[priorBitmap+slot/8]^=(byte)(1<<(slot%8));
            Reject<InvalidDataException>(()=>plan.VerifyPlan(damaged,batches),"changed predecessor bitmap");
            Reject<InvalidDataException>(()=>plan.Recover(previous,batches,damaged,plan.PreviousSha256,plan.FinalSha256),
                "unplanned overwrite of retained bitmap");
            Require(Hash(plan.Snapshot(LabCycleStage.Clean))==Hash(image),"retained bitmap remains intact");
        }
    }
}

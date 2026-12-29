using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void PairMountCheck(string root)
    {
        string timeline=Path.Combine(root,"sample","DemoTimeline.apfs");
        var letters=DriveLetters.Choices();
        Require(letters.Count>=2,"two free letters for dual tests");
        char a=letters[0],b=letters[1];
        void Released()=>Require(SpinWait.SpinUntil(()=>DriveLetters.Free(a) && DriveLetters.Free(b),5000),"both letters returned");

        static VersionComparison Pair(Session s)
        {
            var view=s.Inspect(s.Layout.Single());
            s.Read(view.Selection.Volumes.Single());
            return s.CompareVersions(16);
        }

        using(var src=new BufferSource(File.ReadAllBytes(timeline)))
        using(var session=new Session(src,"timeline","timeline"))
        using(var bystander=new Session(new BufferSource(File.ReadAllBytes(timeline)),"separate","separate"))
        {
            var pair=Pair(session);
            var other=Pair(bystander);
            Reject<InvalidOperationException>(()=>session.AttachBoth(other,a,b,true),"foreign review");
            Reject<ArgumentException>(()=>session.AttachBoth(pair,'C',b,true),"invalid first drive");
            Reject<ArgumentException>(()=>session.AttachBoth(pair,a,'C',true),"invalid second drive");
            Reject<ArgumentException>(()=>session.AttachBoth(pair,a,char.ToLowerInvariant(a),true),"same letter");
            Reject<InvalidOperationException>(()=>session.AttachBoth(pair,a,b),"historical drive opt in");
            Released();
            using(var held=bystander.Attach(b))
            {
                Reject<IOException>(()=>session.AttachBoth(pair,a,b,true),"second drive in use");
                Reject<IOException>(()=>session.AttachBoth(pair,b,a,true),"first drive in use");
                held.Check();
                Require(DriveLetters.Free(a) && !session.Failed && session.Mount==null,"preflight failure nonmutating");
            }
            Released();

            // Win the second letter in the middle of first-drive startup from an independent, synthetic session.
            // This forces the real second mount path to abort. It must never evict the new owner.
            int owner=Environment.CurrentManagedThreadId;
            MountedVolumes? raced=null;
            src.ReadTrace=(_,_)=>{
                if(Environment.CurrentManagedThreadId==owner && raced==null && !DriveLetters.Free(a))
                    raced=bystander.Attach(b);
            };
            Reject<IOException>(()=>session.AttachBoth(pair,a,b,true),"second drive taken after preflight");
            src.ReadTrace=null;
            Require(raced is {Ready:true} && DriveLetters.Free(a) && session.Mount==null && !session.Failed,"only owned drive rolled back");
            raced!.Check();
            bystander.Unmount();
            Released();
            Console.WriteLine("PASS  dual preflight and mid-attach letter race, independent mount survives rollback");

            var journal=pair.Diff.Rows.Single(r=>r.Current?.ObjectId==41);
            var schedule=pair.Diff.Rows.Single(r=>r.Current?.ObjectId==42);
            var baseline=session.CompareFile(pair,journal);
            var same=session.CompareFile(pair,schedule);
            Require(!baseline.Same && same.Same,"fixture baselines");
            int signals=0;
            session.Unmounted+=()=>Interlocked.Increment(ref signals);
            using(var mounted=session.AttachBoth(pair,a,b,true))
            {
                mounted.Check();
                var ca=mounted.Current;
                var cb=mounted.Reference!;
                Require(mounted.Ready && mounted.Comparison==pair && ca.Role==MountRole.Current && cb.Role==MountRole.Reference &&
                    ca.Letter==a && cb.Letter==b,"distinct mount identities");
                string la=new DriveInfo(ca.Root).VolumeLabel,lb=new DriveInfo(cb.Root).VolumeLabel;
                Require(la.StartsWith("当前只读 20 · ") && lb.StartsWith("对照旧版 16 · "),"distinct labels: "+la+" / "+lb);
                Reject<InvalidOperationException>(()=>session.OpenReference(pair),"no switching during dual mount");
                Reject<InvalidOperationException>(()=>session.CompareFile(pair,journal),"no changing review while mounted");
                Reject<InvalidOperationException>(()=>session.Attach(a),"no third drive");
                Reject<InvalidOperationException>(()=>session.CheckSpace(),"no policy mutation");
                var current=Path.Combine(ca.Root,journal.Current!.Path.TrimStart('\\'));
                var reference=Path.Combine(cb.Root,journal.Reference!.Path.TrimStart('\\'));
                Parallel.For(0,40,i=>{
                    bool left=i%2==0;
                    Require(Digest(left?current:reference).Equals(left?baseline.CurrentSha256:baseline.ReferenceSha256,
                        StringComparison.OrdinalIgnoreCase),"Windows paired contents");
                });
                Require(Digest(Path.Combine(ca.Root,schedule.Current!.Path.TrimStart('\\')))==
                    Digest(Path.Combine(cb.Root,schedule.Reference!.Path.TrimStart('\\'))),"identical content different mapping");
                Require(ca.Counters.Reads>0 && cb.Counters.Reads>0 && ca.Counters.Errors==0 && cb.Counters.Errors==0,
                    "independent read counters");
                // Both targets are the explicitly checked in-memory fixture drives, never the user's media.
                mounted.Check();
                Denied(()=>File.WriteAllText(current,"blocked"),"current overwrite");
                Denied(()=>File.WriteAllText(reference,"blocked"),"reference overwrite");
                mounted.Check();
                session.Unmount();
                Require(signals==1 && session.Mount==null && !mounted.Ready,"explicit pair disposal exactly once");
            }
            Released();
            Console.WriteLine("PASS  paired Windows reads, version-specific labels, independent counters and write denial");
            for(int n=0;n<6;n++)
            {
                using var again=session.AttachBoth(pair,a,b,true);
                if(n<2)(n==0?again.Current:again.Reference!).Dispose();
                else Parallel.Invoke(session.Unmount,session.Unmount,again.Dispose,again.Reference!.Dispose,again.Current.Dispose);
                Require(SpinWait.SpinUntil(()=>session.Mount==null && Volatile.Read(ref signals)==n+2,5000) &&
                    !session.Failed && !again.IsMounted,"stopped sibling and one notification");
                Released();
            }
            Require(session.CompareFile(pair,journal)==baseline && session.CompareFile(pair,schedule)==same,"original view remains usable");
            Console.WriteLine("PASS  either host stopping releases the other, concurrent closes and reuse");
        }
        foreach(string fault in new[]{"reference","current","source"})
        {
            using var src=new BufferSource(File.ReadAllBytes(timeline));
            using var session=new Session(src,"timeline","timeline");
            var pair=Pair(session);
            using var group=session.AttachBoth(pair,a,b,true);
            int signals=0;
            session.Unmounted+=()=>Interlocked.Increment(ref signals);
            if(fault=="source")
            {
                src.ChangeByteForTest(7*4096+50);
                Reject<InvalidDataException>(()=>pair.ReferenceTree.Verify(),"source changed while mounted");
            }
            else (fault=="reference"?pair.ReferenceTree:pair.CurrentTree).Invalidate(new IOException("fixture "+fault));
            Require(SpinWait.SpinUntil(()=>session.Mount==null && Volatile.Read(ref signals)==1,5000) &&
                !group.IsMounted && session.Failed && pair.CurrentTree.Faulted && pair.ReferenceTree.Faulted,"linked failure "+fault);
            Reject<IOException>(()=>session.Attach(a,true),"no reuse of failed medium");
            Released();
        }
        Console.WriteLine("PASS  failures on either side or changed medium invalidate both views");
        using(var s=Session.Image(Path.Combine(root,"sample","CrossedIndex.apfs")))
        {
            var pair=Pair(s);
            var row=pair.Diff.Rows.Single(r=>r.Current?.ObjectId==41);
            using var group=s.AttachBoth(pair,a,b,true);
            group.Check();
            Require(File.ReadAllBytes(Path.Combine(group.Root,row.Current!.Path.TrimStart('\\'))).Length>0,"current still readable");
            bool denied=false;
            try{File.ReadAllBytes(Path.Combine(group.Reference!.Root,row.Reference!.Path.TrimStart('\\')));}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){denied=true;}
            Require(denied && !s.Failed && group.Ready,"known later index denied without losing good mount");
        }
        Released();
        using(var s=Session.Image(Path.Combine(root,"fixtures","snapshot.img")))
        {
            var view=s.Inspect(s.Layout.Single());
            var volume=view.Selection.Volumes.Single();
            var snaps=view.Selection.GetSnapshots(volume);
            var first=snaps.Single(x=>x.Name=="Snapshot 0");
            var last=snaps.Single(x=>x.Name=="Snapshot 511");
            s.Read(volume,first);
            var pair=s.CompareVersions(fromSnapshot:last.Xid);
            using var group=s.AttachBoth(pair,a,b,true);
            group.Check();
            Require(new DriveInfo(group.Root).VolumeLabel.StartsWith("当前快照 "+first.Xid+" · ") &&
                    new DriveInfo(group.Reference!.Root).VolumeLabel.StartsWith("对照快照 "+last.Xid+" · "),"snapshot label identity");
            Require(File.ReadAllText(Path.Combine(group.Root,"file"))=="Snapshot 0\n" &&
                File.ReadAllText(Path.Combine(group.Reference!.Root,"file"))=="Snapshot 511\n","snapshot Windows data");
            s.Dispose();
            Require(!group.IsMounted && s.Mount==null,"session closure releases pair");
        }
        Released();
        Console.WriteLine($"PASS  overlapping historical entry blocked and real named snapshots side by side, {count} checks");
    }
}

using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader;
using System.Collections;
using System.Runtime.InteropServices;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void FreshRevisionTests(string root)
    {
        int before=count;
        string project=Environment.CurrentDirectory,artifacts=Path.Combine(project,"artifacts");
        Require((root=="artifacts" || root==artifacts) && typeof(Suite).Assembly.Location.StartsWith(
            Path.Combine(project,"tests","bin")+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),
            "local test assembly only");
        using var pin=new InputPath(artifacts);
        string scratch=Directory.CreateDirectory(Path.Combine(artifacts,"scratch")).FullName;
        using var scratchPin=new InputPath(scratch);
        CycleCases.Revisions(Path.Combine(scratch,"fresh-revision-"+Guid.NewGuid().ToString("N")));
        Console.WriteLine($"PASS  {count-before} exclusive new-image revision checks");
    }

    static partial class CycleCases
    {
        sealed class LastBatch(ImageBatch[] source,Action onLast):IReadOnlyList<ImageBatch>
        {
            public int Count=>source.Length;
            public ImageBatch this[int index]
            {
                get
                {
                    if(index==source.Length-1)onLast();
                    return source[index];
                }
            }
            public IEnumerator<ImageBatch> GetEnumerator()
            {
                for(int i=0;i<Count;i++)yield return this[i];
            }
            IEnumerator IEnumerable.GetEnumerator()=>GetEnumerator();
        }

        static ImageBatch[] RevisionPages(LabCycle plan)=>plan.Plan().Select(b=>new ImageBatch(
            b.Pages.Select(p=>new ImagePage(p.Block,p.BeforeSha256,p.After)).ToArray())).ToArray();

        static void RevisionSuccess(string path,int mib,int last)
        {
            var plan=new LabCycle(mib,Version(2));
            string partial;
            using(var file=FreshImageFile.CreateRevisable(path,plan.ExpectedSize))
            {
                partial=file.PartialPath;
                var copy=plan.Snapshot(LabCycleStage.Blank);
                file.Append(copy);
                using(var view=file.Seal())view.Read(0,copy);
                Require(Hash(copy)==plan.PreviousSha256,"verified seed");
                for(int xid=2;xid<=last;xid++)
                {
                    if(xid>2)plan=plan.Advance(Version(xid));
                    var batches=RevisionPages(plan);
                    Require(batches.Length==7 && (xid<4?batches[0].Pages.Count==0:
                        batches[0].Pages.Single().Block!=batches[^2].Pages.Single().Block),
                        "retirement and checkpoint use separate descriptor pages");
                    // Replace an earlier list and corrupt its original memory
                    // from the final indexer. Neither may affect frozen writes.
                    bool touched=false;
                    var supplied=new LastBatch(batches,()=>
                    {
                        var page=batches[1].Pages[0];
                        Require(MemoryMarshal.TryGetArray(page.After,out var backing),"mutable caller page");
                        backing.AsSpan()[0]^=1;
                        batches[1]=new([]);
                        touched=true;
                    });
                    using var revised=file.Revise(plan.PreviousSha256.ToLowerInvariant(),
                        plan.FinalSha256.ToLowerInvariant(),supplied);
                    revised.Read(0,copy);
                    Require(touched && file.Written==copy.Length && revised.Length==copy.Length &&
                        file.Sha256==plan.FinalSha256 && copy.AsSpan().SequenceEqual(plan.Snapshot(LabCycleStage.Clean)) &&
                        file.PartialPath==partial && !File.Exists(path),"same stage and exact verified revision");
                    CheckVersions(copy,Math.Max(1,xid-2),xid);
                    Reject<IOException>(()=>{using var other=File.Open(partial,FileMode.Open,FileAccess.Read,
                        FileShare.ReadWrite|FileShare.Delete);},"no independent access between revisions");
                }
                file.Commit();
                Reject<InvalidOperationException>(()=>file.Revise(plan.PreviousSha256,plan.FinalSha256,RevisionPages(plan)),
                    "cannot revise after publication");
            }
            Require(!File.Exists(partial) && Hash(File.ReadAllBytes(path))==plan.FinalSha256,"only last state published");
            Reject<IOException>(()=>FreshImageFile.CreateRevisable(path,plan.ExpectedSize),"cannot adopt existing image");
        }

        internal static void Revisions(string folder)
        {
            if(!CreateCycleDirectory(folder,0))throw new IOException("Cannot create a new revision test folder.");
            using var pin=new InputPath(folder);
            string PathFor(string name)=>Path.Combine(folder,name+".apfs");
            foreach(long bad in new[]{-1L,0,Size-1,Size+1,8<<20,192<<20,long.MaxValue})
                Reject<ArgumentOutOfRangeException>(()=>FreshImageFile.CreateRevisable(PathFor("bad"),bad),
                    "unsupported geometry");
            Require(!Directory.EnumerateFileSystemEntries(folder).Any(),"bad geometry rejected before creation");
            foreach(int mib in new[]{64,128})
            {
                // Exercise admission without allocating either large image.
                using var empty=FreshImageFile.CreateRevisable(PathFor("size-"+mib),mib<<20);
                Require(empty.Written==0 && new FileInfo(empty.PartialPath).Length==0,"empty large staging handle");
            }

            RevisionSuccess(PathFor("rolling"),4,18);
            var plan=new LabCycle(4,Version(2));
            byte[] seed=plan.Snapshot(LabCycleStage.Blank);
            string before=plan.PreviousSha256,after=plan.FinalSha256;
            void Fail<T>(string name,Action<FreshImageFile,ISource,ImageBatch[]> attempt,
                bool revised=false,bool inspect=true,bool ordinary=false) where T:Exception
            {
                string path=PathFor(name),partial;
                using(var file=ordinary?FreshImageFile.Create(path,Size):FreshImageFile.CreateRevisable(path,Size))
                {
                    partial=file.PartialPath;
                    file.Append(seed);
                    using var old=file.Seal();
                    if(inspect)old.Read(0,new byte[1]);
                    Reject<T>(()=>attempt(file,old,RevisionPages(plan)),name);
                    Reject<InvalidOperationException>(()=>file.Commit(),"terminal failure "+name);
                    Reject<InvalidOperationException>(()=>file.Revise(before,after,RevisionPages(plan)),"no retry "+name);
                }
                Require(!File.Exists(path) && Hash(File.ReadAllBytes(partial))==(revised?after:before),
                    "retained unpublished bytes "+name);
            }

            Fail<InvalidOperationException>("ordinary",(f,_,b)=>f.Revise(before,after,b),ordinary:true);
            Fail<InvalidOperationException>("unread",(f,_,b)=>f.Revise(before,after,b),inspect:false);
            Fail<InvalidDataException>("wrong-base",(f,_,b)=>f.Revise(after,before,b));
            Fail<InvalidDataException>("wrong-result",(f,_,b)=>f.Revise(before,before,b));
            void LastPage(string name,Func<ImagePage,ImagePage> change)=>Fail<InvalidDataException>(name,(f,_,b)=>
            {
                b[^1]=new([change(b[^1].Pages.Single())]);
                f.Revise(before,after,b);
            });
            LastPage("last-preimage",p=>p with{BeforeSha256=before});
            LastPage("past-end",p=>p with{Block=Size/B});
            LastPage("short",p=>p with{After=p.After[..^1]});
            Fail<InvalidDataException>("duplicate",(f,_,b)=>
            {
                b[0]=b[^2];
                f.Revise(before,after,b);
            });
            Fail<InvalidDataException>("order",(f,_,b)=>
            {
                b[1]=new(b[1].Pages.Reverse().ToArray());
                f.Revise(before,after,b);
            });
            Fail<InvalidDataException>("unchanged",(f,_,b)=>
            {
                b[0]=new([new(Size/B-1,PageHash(seed.AsSpan(Size-B)),seed.AsMemory(Size-B))]);
                f.Revise(before,after,b);
            });
            Fail<OperationCanceledException>("cancel",(f,_,b)=>
            {
                using var stop=new CancellationTokenSource();
                f.Revise(before,after,new LastBatch(b,stop.Cancel),stop.Token);
            });
            Fail<InvalidOperationException>("reentry",(f,_,b)=>f.Revise(before,after,new LastBatch(b,()=>
            {
                var pending=Task.Run(()=>Reject<InvalidOperationException>(()=>f.Commit(),"nested publish rejected"));
                Require(pending.Wait(TimeSpan.FromSeconds(10)),"no lock held across caller code");
            })));
            Fail<InvalidOperationException>("stale-reader",(f,old,b)=>
            {
                using var updated=f.Revise(before,after,b);
                updated.Read(0,new byte[1]);
                byte[] destination=[1,2,3];
                try{old.Read(0,destination);}
                finally{Require(destination is [0,0,0],"stale reader cleared");}
            },revised:true);
            Fail<InvalidOperationException>("inspection-reset",(f,_,b)=>
            {
                using var updated=f.Revise(before,after,b);
                updated.Read(0,[]);
                f.Commit();
            },revised:true);
            RevisionSuccess(PathFor("medium"),16,4);
        }
    }
}

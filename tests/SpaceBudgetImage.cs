using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Dedicated integration fixture only. No caller-supplied image or destination,
    // no device access and no traversal of the 24 TB logical address space.
    public static string SpaceBudgetImage()
    {
        const long length=24_000_000_000_000L;
        const string expected="2ECF87DFDF57ABF94BEB662F9E54ACFF5985B09744AA5594382FCFBC3E5B81FA";
        var timer=Stopwatch.StartNew();
        string bin=Path.GetDirectoryName(typeof(Suite).Assembly.Location)!;
        string root=Path.GetFullPath(Path.Combine(bin,@"..\..\..\.."));
        Require(bin==Path.Combine(root,@"tests\bin\Release\net10.0-windows"),"fixed release test location");
        using var scratch=new InputPath(Path.Combine(root,@"artifacts\scratch"));
        Require(Path.TrimEndingDirectorySeparator(Path.GetTempPath()).Equals(scratch.Folder,StringComparison.OrdinalIgnoreCase),
            "fixture temp must be project scratch");
        string demo=Path.Combine(root,@"artifacts\sample\DemoReader.apfs");
        using var input=new ImageSource(demo);
        Require(input.Length==4*MiB,"fixed demo length");
        byte[] original=new byte[4*MiB];
        input.Read(0,original);
        Require(Convert.ToHexString(SHA256.HashData(original))==expected,"pinned synthetic demo");
        using var run=new InputPath(Directory.CreateTempSubdirectory("space-budget-").FullName);
        long stored=0;
        string Build(bool excess)
        {
            string path=Path.Combine(run.Folder,excess?"over.sparsebundle":"sparse.sparsebundle");
            using var model=new TallSpace(original,length,30000);
            // Unstored portions of a sparsebundle read as zero. Explicit
            // zero allocation maps retain the exact same free-block counts.
            if(excess)model.DeclareMaps(130_000,allocated:false);
            model.WriteBudgetBundle(path);
            using var session=Session.Image(path);
            Require(session.Device==null && session.SparseInfo is {LogicalBytes:length,StoredBytes:<16*MiB,
                SuppliedBands:>0 and <=16} && session.ImageCheck==null,"bounded synthetic bundle inventory");
            stored+=session.SparseInfo!.StoredBytes;
            var view=session.Inspect(session.Layout.Single());
            var cat=session.Read(view.Selection.Volumes.Single());
            Require(cat.Stats.ReadableFiles==11 && !cat.Partial &&
                view.Selection.Space.Plan is {Supported:false,CanTryWithinBudget:true,Chunks:178814},
                "synthetic large-volume catalog");
            Reject<NotSupportedException>(()=>session.CheckSpace(),"default dense gate");
            if(excess)
            {
                Reject<SpaceBudgetExceededException>(()=>session.CheckSpaceWithinBudget(),"declared bitmap budget");
                Require(cat.SpaceReview==null && !cat.Partial,"no partial publication");
            }
            else
            {
                var check=session.CheckSpaceWithinBudget();
                Require(check is {Consistent:true,Maps:18,MetadataBytes:5976064,ComparedStreams:9},
                    "sparse bundle allocation metadata "+check);
            }
            Require(!session.Failed && session.ImageCheck==null,"metadata-only session");
            return path;
        }
        string sparse=Build(false),over=Build(true);
        return JsonSerializer.Serialize(new{sparse,over,demo,storedBytes=stored,elapsedMs=timer.ElapsedMilliseconds});
    }

    sealed partial class TallSpace
    {
        internal void WriteBudgetBundle(string path)
        {
            Require(!dense && payload==0 && (allocatedThrough==0 || fill==0) &&
                !Directory.Exists(path) && !File.Exists(path),"fresh synthetic bundle");
            using var bundle=new InputPath(Directory.CreateDirectory(path).FullName);
            using var bands=new InputPath(Directory.CreateDirectory(Path.Combine(path,"bands")).FullName);
            AddMember(bundle.Folder,"Info.plist",Encoding.UTF8.GetBytes(Plist(Length,MiB)));
            // The last payload of this pinned demo is block 160. Never
            // synthesize an absent band by seeking into a large host file.
            Require(!prefix.AsSpan(161*Bs).ContainsAnyExcept((byte)0),"bounded demo prefix");
            AddMember(bands.Folder,"0",prefix.AsSpan(0,161*Bs));
            const int width=MiB/Bs;
            int count=1;
            foreach(var group in pages.GroupBy(p=>p.Key/width))
            {
                Require(++count<=16 && group.Key>0,"bounded band count");
                byte[] data=new byte[MiB];
                int end=0;
                foreach(var (block,page) in group)
                {
                    int offset=(int)(block%width)*Bs;
                    page.CopyTo(data.AsSpan(offset,Bs));
                    end=Math.Max(end,offset+Bs);
                }
                AddMember(bands.Folder,group.Key.ToString("x",CultureInfo.InvariantCulture),data.AsSpan(0,end));
            }
        }
    }
}

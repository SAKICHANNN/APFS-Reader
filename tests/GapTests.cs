using Apfs.Core;
using Apfs.Export;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    internal static string GapHash(int id)=>Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"payload {id}\n")));
    static byte[] GapManifest(bool wrong=false)
    {
        var rows=new List<object[]>();
        for(int i=1;i<=11;i++)
        {
            string path="相片/"+(char)('A'+i)+".txt";
            rows.Add([path,i==3?13:12,GapHash(wrong && i==2?121:100+i),path,"copied"]);
        }
        foreach(var other in new[]{"相片/b.txt","相片/B.txt/nested","不存在/相片/B.txt","其他/C.txt"})
            rows.Add([other,12,GapHash(101),other,"matched"]);
        return JsonSerializer.SerializeToUtf8Bytes(rows);
    }

    static void GapCases(string directory)
    {
        DetachedSpace(directory);
        byte[] raw=File.ReadAllBytes(Path.Combine(directory,"Gaps.apfs"));
        using var source=new BufferSource(raw);
        var cat=Open(source);
        var folder=cat.Find("相片")!;
        Require(cat.Log.Partial && cat.Stats is {LocatedBranches:1,FoldersWithGaps:1,VisibleFiles:3,UnreachableFiles:12},
            "isolate one missing leaf");
        Require(folder is {MissingBranches:1,ReportedChildren:13,Children.Count:2} && cat.Root.MissingBranches==0 &&
            cat.Find("其他")!.MissingBranches==0,"gap is confined to intended parent");
        Require(cat.Find("相片/B.txt")==null && cat.Find("其他/B.txt")?.Readable==true && source.DataReads==0,
            "no unattached name or fallback admitted");
        var list=DigestList.Parse(Encoding.UTF8.GetBytes(new string('0',64)+"  相片/B.txt"),"",false,default);
        var row=DigestReview.Preview(cat,cat.Root,list).Rows.Single();
        Require(row.Outcome==DigestOutcome.Missing && row.Reason!.Contains("分支") && row.CandidateId==null,
            "coverage reason, no candidate without expected size");
        Require(cat.DetachedSummary is {Considered:12,NoName:1,Ambiguous:2,InvalidLayout:2,
            Unsupported:3,Overlap:1,Eligible:3,BudgetExceeded:false},"only complete simple detached extents");
        var gapList=DigestList.Parse(GapManifest(),"",false,default);
        var preview=DigestReview.Preview(cat,cat.Root,gapList);
        Require(preview.Totals is {Missing:15,Eligible:0,Candidates:2,CandidateBytes:24} &&
            preview.Rows[0].CandidateId==101 && preview.Rows[1].CandidateId==102 &&
            preview.Rows.Skip(2).All(r=>r.CandidateId==null) &&
            preview.Rows[4].CandidateExcluded!.Contains("元数据") && preview.Rows[5].CandidateExcluded!.Contains("重叠"),
            "require exact parent, name, case, size, single claim, eligible data and missing leaf only");
        Require(preview.Verify(true).Totals is {Missing:15,Compared:0,Candidates:2} && source.DataReads==0 &&
            cat.Root.Descendants().All(x=>x.ObjectId is not (>=101 and <=114)),
            "normal verification never reads a detached hint or changes the tree");
        var rng=new Random(7132);
        for(int trial=0;trial<32;trial++)
        {
            var spans=Enumerable.Range(0,128).Select(i=>new Run(i*4L,1+rng.Next(768),1+rng.Next(7))).ToList();
            var index=new FileTree.OverlapIndex([spans],spans.Count,default);
            foreach(var a in spans)
            {
                bool single=spans.Count(b=>a.Physical<b.Physical+b.Count && b.Physical<a.Physical+a.Count)==1;
                Require(index.Unique([a],default)==single,"interval overlap reference");
            }
        }
        Require(Encoding.UTF8.GetString(Contents(cat,"相片/Z.txt"))=="payload 120\n","healthy sibling after gap");

        static Span<byte> Key(Span<byte> page,int i)
        {
            int start=56+BinaryPrimitives.ReadUInt16LittleEndian(page[42..]);
            return page[(start+BinaryPrimitives.ReadUInt16LittleEndian(page[(56+i*8)..]))..];
        }
        var damaged=(byte[])raw.Clone();
        var inodePage=damaged.AsMemory(32*4096,4096);
        var node=new TreePage(inodePage,32,false,false);
        int selected=Enumerable.Range(0,node.Count).Single(i=>node.Key(i).U64(0)==((8UL<<60)|103));
        Require(inodePage.Span.Overlaps(node.Value(selected),out var offset),"detached extent in fixture");
        inodePage.Span[offset+7]=1;
        BinaryPrimitives.WriteUInt64LittleEndian(inodePage.Span[(offset+8)..],301);
        FixtureChecksum(inodePage.Span);
        using var flagged=new BufferSource(damaged);
        var guarded=Open(flagged);
        Require(guarded.Detached.Find(30,"B.txt",12)==null && guarded.Detached.Find(30,"D.txt",12)==null &&
            guarded.Detached.Find(30,"C.txt",12)?.Id==102 && flagged.DataReads==0,
            "unsupported flagged range still prevents another candidate aliasing its bytes");
        damaged=(byte[])raw.Clone();
        var leaf=damaged.AsSpan(31*4096,4096);
        BinaryPrimitives.WriteUInt64LittleEndian(Key(leaf,0),(9UL<<60)|12);
        FixtureChecksum(leaf);
        using var altered=new BufferSource(damaged);
        var reduced=Open(altered);
        Require(reduced.Log.Count("tree.branch")==2 && reduced.Find("相片/Z.txt")==null &&
            reduced.Find("相片/A.txt")?.Readable==true,"resealed child beyond parent bounds rejected as a unit");
        damaged=(byte[])raw.Clone();
        var root=damaged.AsSpan(28*4096,4096);
        BinaryPrimitives.WriteUInt64LittleEndian(Key(root,2),(9UL<<60)|29);
        FixtureChecksum(root);
        using var unordered=new BufferSource(damaged);
        Reject<InvalidDataException>(()=>Open(unordered),"reordered internal separators");
        Console.WriteLine("PASS  localized missing directory branch, wrong subtree rejection and no inferred paths");
    }
}

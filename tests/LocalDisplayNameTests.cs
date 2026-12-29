using System.Text;
using System.Text.Json;
using Apfs.Core;
using Apfs.Export;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void LocalDisplayNameTests(string root,string tmp)
    {
        // Preserve the directory key widths and data extents. In particular the
        // old on-disk Windows spelling and a literal "~200F" are different files.
        const string hidden="旅行\u200F.txt",literal="旅行~200F.txt",separator="空\u2028图.txt";
        const string parent="北\u200F道",emoji="👩\u200D💻1.jpg",persian="می\u200Cروم";
        var data=File.ReadAllBytes(Path.Combine(root,"sample","DemoTimeline.apfs"));
        void Rename(string oldName,string name)
        {
            var leaf=data.AsSpan(29*4096,4096);
            var before=Encoding.UTF8.GetBytes(oldName+"\0");
            var after=Encoding.UTF8.GetBytes(name+"\0");
            int at=leaf.IndexOf(before);
            Require(at>0 && leaf.LastIndexOf(before)==at && before.Length==after.Length,"unique equal-width demo key");
            after.CopyTo(leaf[at..]);
        }
        Rename("备忘录.txt",hidden);
        Rename("采访提纲.md",literal);
        Rename("空文件.txt",separator);
        Rename("北海道",parent);
        Rename("海岸日记.txt",emoji);
        Rename("行程表.csv",persian);
        FixtureChecksum(data.AsSpan(29*4096,4096));
        using var source=new BufferSource(data);
        var catalog=Open(source);
        var docs=catalog.Find("项目资料")!;
        var trip=catalog.Find("旅行手记")!;
        var marked=docs.Child(hidden)!;
        var plain=docs.Child(literal)!;
        var line=docs.Child(separator)!;
        var nested=trip.Child(parent)!;
        var child=nested.Children.Single();
        Require(marked is {ObjectId:45,Renamed:false} && plain is {ObjectId:44,Renamed:false} &&
            line is {ObjectId:46,Renamed:false} && trip.Child(emoji)?.ObjectId==41 && trip.Child(persian)?.ObjectId==42,
            "legacy names and distinct literal spelling preserved");
        string Folder(string name)=>Directory.CreateDirectory(Path.Combine(tmp,"display-names",name)).FullName;
        string Put(string dir,string name,Entry entry)
        {
            string path=Path.Combine(dir,name);
            using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write);
            output.Write(Contents(catalog,entry.Path));
            return path;
        }
        string old=Folder("exact");
        Put(old,hidden,marked);Put(old,literal,plain);Put(old,separator,line);
        var preview=LocalReview.Preview(catalog,docs,old);
        var complete=preview.Verify(true);
        Require(complete.AllVisibleMatch && !complete.MayCopy && complete.Totals is {Matches:3,Missing:0,Blocked:0} &&
            complete.Rows.Single(r=>r.Relative==hidden).Source==marked && complete.Rows.Single(r=>r.Relative==literal).Source==plain &&
            complete.Rows.Single(r=>r.Source==plain).SourceHash!=complete.Rows.Single(r=>r.Source==marked).SourceHash,
            "legacy local copies match distinct file bodies without supplementary copy");
        string partial=Folder("literal-only");
        Put(partial,literal,plain);Put(partial,separator,line);
        var missing=LocalReview.Preview(catalog,docs,partial).Verify();
        Require(missing.Rows.Single(r=>r.Source==marked).Status==LocalStatus.Missing &&
            missing.Rows.Single(r=>r.Source==plain).Status==LocalStatus.Match && missing.Choices.Missing.Files==1,
            "never substitute the literal spelling for a missing directional mark");

        string tree=Folder("tree");
        string branch=Directory.CreateDirectory(Path.Combine(tree,parent)).FullName;
        Put(branch,child.Name,child);
        Put(tree,emoji,trip.Child(emoji)!);Put(tree,persian,trip.Child(persian)!);
        var family=LocalReview.Preview(catalog,trip,tree).Verify();
        var below=LocalReview.Preview(catalog,nested,branch).Verify();
        Require(family.AllVisibleMatch && !family.MayCopy && family.Totals is {FoldersPresent:1,Matches:3} &&
            below.AllVisibleMatch && below.Rows.Single().Relative==child.Name,"parent above selected root and ordinary joiners");
        var chosen=LocalReview.Preview(catalog,plain,Put(old,"local\u0085name.txt",plain)).Verify();
        Require(chosen.AllVisibleMatch && !chosen.MayCopy && chosen.Rows.Single().Relative=="local\u0085name.txt",
            "explicit local name can independently require review");

        static void Check(LocalReview review,params Entry[] warned)
        {
            Require(review.Totals is {IdentityWarnings:0,RenamedPaths:0} && review.Totals.NameReview==warned.Length &&
                review.Totals.Attention==warned.Length,
                $"{review.State} expected {warned.Length} display warnings, got name review {review.Totals.NameReview}, "+
                $"attention {review.Totals.Attention}, identity {review.Totals.IdentityWarnings}, renamed {review.Totals.RenamedPaths}");
            var summary=JsonSerializer.SerializeToElement(review.Summary(),JsonSerializerOptions.Web);
            Require(summary.GetProperty("totals").GetProperty("displayWarnings").GetInt32()==warned.Length,
                "summary preserves display warning count");
            foreach(var row in review.Rows)
            {
                bool expected=warned.Contains(row.Source);
                var item=JsonSerializer.SerializeToElement(LocalReview.Item(row),JsonSerializerOptions.Web);
                Require(row.NeedsNameReview==expected && row.Issue==expected && !row.PathRenamed &&
                    item.GetProperty("displayWarning").GetBoolean()==expected &&
                    item.GetProperty("needsNameReview").GetBoolean()==expected &&
                    item.GetProperty("outcome").GetString()==row.Status.ToString() &&
                    item.GetProperty("relative").GetString()==row.Relative && item.GetProperty("path").GetString()==row.Source.Path,
                    "row JSON preserves the exact path and reports display risk independently of body outcome");
            }
        }
        Check(preview,marked,line);
        Check(complete,marked,line);
        Check(missing,marked,line);
        Check(family,nested,child);
        Check(below,child);
        Check(chosen,plain);
        Console.WriteLine("PASS  exact local names, display warnings on either side, ordinary joiners and distinct literal aliases");
    }
}

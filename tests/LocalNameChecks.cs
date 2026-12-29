using System.Security.Cryptography;
using System.Text.Json;
using Apfs.Core;
using Apfs.Export;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Edit in-memory copies only. Directory display aliases and spelling
    // evidence are independent of a user's explicit local destination name.
    static void LocalNameChecks(string root,string tmp)
    {
        LocalDisplayNameTests(root,tmp);
        static string Put(string path,byte[] bytes)
        {
            using var f=new FileStream(path,FileMode.CreateNew);
            f.Write(bytes);
            return path;
        }
        var folder=Directory.CreateDirectory(Path.Combine(tmp,"local-name-observations")).FullName;
        byte[] data=File.ReadAllBytes(Path.Combine(root,"fixtures","case_sensitive.img"));
        Require(Convert.ToHexString(SHA256.HashData(data))=="8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2",
            "known link fixture");
        // Parent 19, five bytes including NUL. Change only the sibling name.
        ReadOnlySpan<byte> key="\u0013\0\0\0\0\0\0\0\u0005\0file\0"u8;
        int at=data.AsSpan().IndexOf(key);
        Require(at>0 && data.AsSpan().LastIndexOf(key)==at,"unique sibling in the reference");
        data[at+10]=(byte)'F';
        FixtureChecksum(data.AsSpan(at/4096*4096,4096));
        using var source=new BufferSource(data);
        var catalog=Open(source);
        var file=catalog.Find("dir/file")!;
        var peer=catalog.Find("hardlink")!;
        Require(!catalog.NeedsAttention && file.IdentityNotice!=null && peer.IdentityNotice==null &&
            file.ObjectId==peer.ObjectId,"spelling is a per-name advisory in a complete view");
        byte[] content=Contents(catalog,file.Path);
        var saved=Put(Path.Combine(folder,"saved.bin"),content);
        var preview=LocalReview.Preview(catalog,file,saved);
        Require(preview.Totals is {NameReview:1,IdentityWarnings:1,RenamedPaths:0,Pending:1,Blocked:0,Attention:1} &&
            preview.Rows.Single() is {Issue:true,Blocked:false,Different:false},"name warning persists before hashing");
        var result=preview.Verify(true);
        Require(result.AllVisibleMatch && !result.Limited && !result.MayCopy &&
            result.Totals is {Matches:1,NameReview:1,Compared:1,Attention:1,Blocked:0,Different:0} &&
            result.Rows.Single() is {Issue:true,Status:LocalStatus.Match,Blocked:false,Different:false},
            "name warning never changes matching bytes or offers a duplicate copy");
        var json=JsonSerializer.SerializeToElement(LocalReview.Item(result.Rows.Single()),JsonSerializerOptions.Web);
        Require(json.GetProperty("identityNotice").GetString()==file.IdentityNotice &&
            json.GetProperty("needsNameReview").GetBoolean() && !json.GetProperty("pathRenamed").GetBoolean() &&
            json.GetProperty("outcome").GetString()=="Match","JSON preserves both observations");
        var ordinary=LocalReview.Preview(catalog,peer,saved).Verify();
        Require(ordinary.AllVisibleMatch && ordinary.Totals is {NameReview:0,Attention:0} &&
            !ordinary.Rows.Single().Issue,"another hardlink and a chosen local filename have no borrowed warning");
        var blocked=LocalReview.Preview(catalog,file,Directory.CreateDirectory(Path.Combine(folder,"wrong-type")).FullName);
        Require(blocked.Totals is {NameReview:1,Attention:1,Blocked:1,Missing:0,Compared:0} &&
            blocked.Rows.Single() is {Issue:true,Blocked:true,Different:false} && blocked.Eligible==0,
            "name review and restricted access count one affected row and no comparable file");
        using(var guard=new FileStream(saved,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            var locked=preview.Verify();
            Require(locked.Totals is {NameReview:1,Attention:1,ReadErrors:1,Blocked:0,Missing:0,Compared:0} &&
                !locked.AllVisibleMatch,"name review does not conceal a read error");
        }
        content[0]^=1;
        var other=Put(Path.Combine(folder,"other.bin"),content);
        var mismatch=LocalReview.Preview(catalog,file,other).Verify();
        var absent=LocalReview.Preview(catalog,file,Path.Combine(folder,"absent.bin")).Verify();
        Require(mismatch.Totals is {NameReview:1,Attention:1,Mismatches:1,Blocked:0} && mismatch.Choices.Content.Files==1 &&
            absent.Totals is {NameReview:1,Attention:1,Missing:1,Blocked:0} && absent.Choices.Missing.Files==1,
            "overlapping issues counted once with separate save eligibility");

        data=File.ReadAllBytes(Path.Combine(root,"sample","DemoTimeline.apfs"));
        var leaf=data.AsSpan(29*4096,4096);
        int keyAt=leaf.IndexOf("旅行手记\0"u8);
        Require(keyAt>=0,"demo parent in current checkpoint");
        "Travel:2026A"u8.CopyTo(leaf[keyAt..]);
        FixtureChecksum(leaf);
        using var renamedSource=new BufferSource(data);
        var renamed=Open(renamedSource);
        var parent=renamed.Find("Travel~003A2026A")!;
        var nested=parent.Child("北海道")!;
        var item=nested.Children.Single();
        Put(Path.Combine(folder,item.Name),Contents(renamed,item.Path));
        var sub=LocalReview.Preview(renamed,nested,folder).Verify();
        Require(sub.AllVisibleMatch && sub.Totals is {RenamedPaths:1,IdentityWarnings:0,NameReview:1,Attention:1} &&
            sub.Rows.Single() is {AncestorRenamed:true,PathRenamed:true,Source.Renamed:false,Issue:true,Blocked:false} &&
            item.OriginalPath=="/Travel:2026A/北海道/"+item.Name && sub.Rows[0].Relative==item.Name,
            "conversion above selected folder preserved without changing local lookup");
        var missingTree=LocalReview.Preview(renamed,renamed.Root,Directory.CreateDirectory(Path.Combine(folder,"empty")).FullName);
        Require(missingTree.Rows.Single(r=>r.Source==parent) is {AncestorRenamed:false,PathRenamed:true} &&
            missingTree.Totals is {Count:15,Missing:15,RenamedPaths:5,NameReview:5,Attention:15,Blocked:0},
            "count path conversions and misses once per affected row");
        Console.WriteLine("PASS  local name warnings, renamed ancestors, independent byte counts and scopes");
    }
}

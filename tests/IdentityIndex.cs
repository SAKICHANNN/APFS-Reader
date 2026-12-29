using Apfs.Core;
using Apfs.Export;
using Apfs.Reader;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void IdentityIndex(string sample,string output)
    {
        var bytes=File.ReadAllBytes(sample);
        Require(Convert.ToHexStringLower(SHA256.HashData(bytes))==
            "51395429e282de3553735f0c9b3129300012a6e47080a1941d560defeeaef4b8","pinned identity fixture");
        using var source=new BufferSource(bytes);
        source.ReadTrace=(offset,length)=>Require(offset+length<=34*4096,"index must not read any file payload");
        using var session=new Session(source,"test","test");
        var catalog=session.Read(session.Inspect(session.Layout.Single()).Selection.Volumes.Single());
        Require(catalog.Stats is {AmbiguousPaths:2,IdentityNotices:2,PathsToReview:4} &&
            catalog.Root.Descendants().Count(e=>e.NeedsNameReview)==catalog.Stats.PathsToReview,
            "separate blocked and advisory path totals");
        var saved=session.SaveIndex(output);
        Require(saved.Origin is {Version:2,Partial:true} &&
            saved.Totals is {Files:4,WithLayout:4,LayoutBytes:54,Issues:4},"two notices and two unavailable paths");
        session.Dispose();
        var index=DirectoryIndex.Open(saved.Path,saved.Sha256);
        CheckSaved(catalog,index);
        var issues=index.Browse(index.Root,true,IndexFilter.Issues).ToArray();
        Require(issues.Length==4 && issues.Count(r=>r is {Kind:EntryKind.Ambiguous,WithLayout:false,
            Problem:not null,IdentityNotice:null})==2 && issues.Count(r=>r is {Kind:EntryKind.File,
            WithLayout:true,Problem:null,IdentityNotice:not null})==2,"warnings independent of layout and problems");
        var first=index.Find("待核对.txt")!;
        Require(first is {Issue:true,Resource:true,IdentityNotice:not null} &&
            index.Browse(index.Find("受影响/导入")!,true,IndexFilter.Issues).Single().Name=="单向警告.txt" &&
            !index.Browse(index.Find("正常")!,true,IndexFilter.Issues).Any(),"per-path notice, resource and subtree filters");
        var lines=File.ReadAllLines(saved.Path);
        Require(lines.Count(x=>x.Contains("\"identityNotice\""))==2,"only affected rows carry the extension");
        void RejectField(int line,string key,JsonNode? value)
        {
            var changed=lines.ToArray();
            var row=JsonNode.Parse(changed[line])!;
            row[key]=value;
            changed[line]=row.ToJsonString();
            using var data=new MemoryStream(RehashedIndex(changed),false);
            Reject<InvalidDataException>(()=>DirectoryIndex.Load(data),"invalid rehashed v2 field "+key);
        }
        RejectField(0,"version",1);
        RejectField(0,"version",3);
        RejectField(index.Find("冲突甲.txt")!.Number+1,"identityNotice","invalid for ambiguous paths");
        RejectField(index.Find("正常/可读.txt")!.Number+1,"identityNotice",null);
        RejectField(first.Number+1,"objectId",0);
        foreach(string issue in new[]{"","  ","bad\0text",new string('a',513)})
            RejectField(first.Number+1,"identityNotice",issue);
        Console.WriteLine("PASS  v1 byte compatibility, v2 identity warnings, layouts, issue scope and rehashed invalid rows");
    }
}

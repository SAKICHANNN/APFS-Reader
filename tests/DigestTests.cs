using Apfs.Core;
using Apfs.Export;
using System.Text;
using System.Text.Json;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void DigestCases(string artifacts,string root,Catalog cat,byte[] source)
    {
        const string welcome="欢迎使用.txt";
        var file=cat.Find(welcome)!;
        var sha=cat.ComputeHash(file);
        string wrong=new('0',64);
        DigestList Parse(string text)=>DigestList.Parse(Encoding.UTF8.GetBytes(text),wrong,false,default);
        var list=Parse($"\uFEFF{sha.ToUpperInvariant()} *./{welcome}\r\n{wrong}  读取测试/分段数据.bin\n{wrong}  其他/{welcome}\n");
        var preview=DigestReview.Preview(cat,cat.Root,list);
        Require(!preview.AllMatched && preview.Totals is {Pending:2,Missing:1,Compared:0,Issues:1} &&
            preview.Rows[1].Expected.Path=="读取测试/分段数据.bin","manifest preview and missing basename");
        var mixed=preview.Verify(true);
        Require(mixed.Totals is {Matches:1,Mismatches:1,Missing:1,Pending:0} && mixed.State==ReviewState.Finished &&
            mixed.Rows[1].First==mixed.Rows[1].Second && !mixed.AllMatched && !cat.Faulted,
            "old digest mismatch independent of read stability");
        ReportCases(root,preview,mixed);
        Reject<InvalidOperationException>(()=>mixed.Verify(),"avoid rechecking a completed review implicitly");
        var positive=DigestReview.Preview(cat,cat.Root,Parse($"{sha}  {welcome}")).Verify();
        Require(positive.AllMatched && positive.Rows[0].First==sha && positive.Rows[0].Second==null &&
            positive.Totals.MatchedBytes==file.Length,"one source read per row");
        var cancelled=preview.Verify(cancel:new(true));
        Require(cancelled.State==ReviewState.Cancelled && !cancelled.AllMatched &&
            cancelled.Totals==preview.Totals && !cat.Faulted,"cancel before reading");
        Reject<ArgumentException>(()=>DigestReview.Preview(cat,file,list),"folder scope");
        Reject<OperationCanceledException>(()=>DigestReview.Preview(cat,cat.Root,list,new(true)),"cancel before lookup");

        var transfer=JsonSerializer.Serialize(new object[][]{
            new object[]{"before.jpg",file.Length,sha,welcome,"copied"},
            new object[]{welcome,42,sha,"读取测试/分段数据.bin","matched"}});
        string name=Path.Combine(root,"reference.json");
        File.WriteAllText(name,transfer,Encoding.UTF8);
        string hash=Digest(name);
        var known=DigestList.Open(name,hash);
        Require(known.Pinned && known.Format==DigestFormat.TransferList && known.ChangedNames==2 &&
            known.TotalBytes==file.Length+42 && known.Sha256.Equals(hash,StringComparison.OrdinalIgnoreCase),"pinned JSON transfer list");
        var size=DigestReview.Preview(cat,cat.Root,known).Verify();
        Require(!size.AllMatched && size.Totals is {SizeMismatch:1,Matches:1} && size.Rows[1].First==null,
            "never read a wrong size or try the original name");
        Reject<InvalidDataException>(()=>DigestList.Open(name,wrong),"pinned list mismatch");
        Reject<ArgumentException>(()=>DigestList.Open(name,"abc"),"invalid list hash");
        Reject<IOException>(()=>DigestList.Open(name+":stream"),"deny alternate data stream");

        foreach(var path in new[]{"../x","/root","dir//file","dir/./file","a/..","Z:file","a\\b","a:b","a\u0000b",
            "\u202eabc","a\tb","././x","a/","","a\r","a\nb","a\u2029b",new string('文',342),string.Join('/',Enumerable.Repeat("a",257))})
            Reject<InvalidDataException>(()=>Parse($"{sha}  {path}"),"unsafe path");
        foreach(var bad in new[]{"","[]","[","[{}]","[[],[]]","[] []",transfer+"x",transfer.Replace("copied","added"),
            transfer.Replace("42,","-1,"),transfer.Replace("\"before.jpg\"","null"),$"{sha}  a\n{wrong} *./a",$"{sha}  a\n{sha}  a",
            $"{sha}  a\n\n","SHA256 (x) = "+sha,sha+" hello",sha+"a  file","w"+sha[1..]+"  x"})
            Reject<InvalidDataException>(()=>Parse(bad),"malformed list");
        var invalid=Encoding.UTF8.GetBytes($"{sha}  a");
        invalid[^1]=255;
        Reject<InvalidDataException>(()=>DigestList.Parse(invalid,wrong,false,default),"invalid UTF8");
        Console.WriteLine("PASS  SHA256SUMS, transfer names, size gates, cancellation, exact path isolation and unsafe input");

        using var adversarial=new BufferSource(File.ReadAllBytes(Path.Combine(artifacts,"sample","Adversarial.apfs")));
        var special=Open(adversarial);
        var dir=special.Find("边界")!;
        string[] paths=["A","a","NUL.txt","e\u0301","é","a~003Ab","PRN"];
        var expected=paths.Select(n=>dir.Children.Single(f=>f.OriginalName==n)).ToArray();
        var custom=Parse(string.Join("\n",expected.Select(e=>$"{special.ComputeHash(e)}  {e.OriginalName}")));
        long before=adversarial.Reads;
        var resolved=DigestReview.Preview(special,dir,custom);
        Require(resolved.Rows.Select(e=>e.File).SequenceEqual(expected) && adversarial.Reads==before,
            "case and normalization distinct, no reads in preview");
        Require(resolved.Verify(true).AllMatched,"verify original APFS spellings including Windows aliases");
        var aliases=Parse($"{wrong}  _NUL.txt\n{wrong}  prn\n{wrong}  云端占位\n{wrong}  缺失记录");
        Require(DigestReview.Preview(special,dir,aliases).Totals is {Unavailable:2,Missing:2,Pending:0},"no guessed fallback");
        Console.WriteLine("PASS  original APFS names, normalization, cloud placeholders and Windows name collisions");

        byte[] mutable=(byte[])source.Clone();
        using var unstable=new TappingSource(mutable){Callback=n=>{if(n==2)mutable[130*4096]^=1;}};
        var live=Open(unstable);
        var interrupted=DigestReview.Preview(live,live.Root,list).Verify(true);
        Require(live.Faulted && interrupted.State==ReviewState.Stopped && !interrupted.AllMatched &&
            interrupted.Totals is {Unstable:1,Pending:1,Missing:1,Matches:0} &&
            interrupted.Rows[0].First!=interrupted.Rows[0].Second,"repeat disagreement stops review, counts all rows");
        Console.WriteLine("PASS  independent digest and repeat disagreement revoke source without skipping unexamined rows");
    }
    sealed class StopReport(CancellationTokenSource token):IProgress<ScanProgress>
    {
        public void Report(ScanProgress value)=>token.Cancel();
    }
    static void ReportCases(string root,DigestReview preview,DigestReview result)
    {
        var initial=ReviewReport.Save(preview,root);
        var saved=ReviewReport.Save(result,root);
        Require(saved.Path!=initial.Path && Digest(initial.Path).Equals(initial.Sha256,StringComparison.OrdinalIgnoreCase) &&
            Digest(saved.Path).Equals(saved.Sha256,StringComparison.OrdinalIgnoreCase),"reports are unique and match independent digests");
        var records=File.ReadLines(saved.Path).Select(x=>JsonDocument.Parse(x).RootElement).ToList();
        Require(records.Count==5 && records[0].GetProperty("items").GetInt32()==3 &&
            records[1].GetProperty("outcome").GetString()=="Match" && records[2].GetProperty("outcome").GetString()=="Mismatch" &&
            records[3].GetProperty("outcome").GetString()=="Missing" && !records[4].GetProperty("allMatched").GetBoolean(),
            "reports preserve every status and rollup");
        using var interrupt=new CancellationTokenSource();
        var files=Directory.EnumerateFileSystemEntries(root).ToHashSet();
        Reject<OperationCanceledException>(()=>ReviewReport.Save(result,root,progress:new StopReport(interrupt),
            cancel:interrupt.Token),"cancel report after first record");
        Require(files.SetEquals(Directory.EnumerateFileSystemEntries(root)),"unpublished report leaves no residue");
        Reject<IOException>(()=>ReviewReport.Save(result,@"\\server\share"),"no network destinations");
        Console.WriteLine("PASS  immutable report, independent hash, all rows, safe cancellation");
    }
}

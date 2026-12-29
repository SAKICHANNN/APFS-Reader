using System.Text;
using System.Text.Json;
using Apfs.Core;
using Apfs.Export;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void ReceiptBudgetTests(CopyPlan plan,string target)
    {
        var edge=new ReceiptBudget(AuditReceipt.MaxLines,AuditReceipt.MaxPaths,AuditReceipt.MaxSourceChars,
            AuditReceipt.MaxBytes,AuditReceipt.MaxLine,OutputDirectory.MaxPathChars);
        edge.Check();
        foreach(var tooLarge in new[]{edge with{Lines=edge.Lines+1},edge with{PathChars=edge.PathChars+1},
            edge with{SourceChars=edge.SourceChars+1},edge with{Bytes=edge.Bytes+1},
            edge with{LongestLine=edge.LongestLine+1},edge with{LongestTarget=edge.LongestTarget+1}})
            Reject<IOException>(tooLarge.Check,"receipt over capacity");
        var measured=ReceiptBudget.Measure(plan,default);
        Require(measured.Lines==17 && measured.LongestTarget>OutputFile.TemporaryNameLength,"receipt staging space");
        Require(measured.PathChars==plan.Parts.Sum(p=>Supplement.Relative(p).Length) &&
            measured.SourceChars==plan.Parts.Sum(p=>VerifiedCopy.RawPath(p.Entry).Length),"path accounting");
        Reject<OperationCanceledException>(()=>ReceiptBudget.Measure(plan,new(true)),"cancelled estimate");
        var previous=Directory.EnumerateFileSystemEntries(target).ToHashSet();
        using(var folder=new OutputDirectory(target))
            Reject<IOException>(()=>folder.Begin(OutputDirectory.MaxPathChars),"long destination before creation");
        Entry synthetic=plan.Catalog.Root;
        string repeated=new('\u0001',1022);
        for(int i=0;i<190;i++)
            synthetic=new(synthetic,"leaf",repeated,(ulong)i+90,EntryKind.Folder,0,null,null,null,null);
        var tooLong=new CopyPlan(plan.Catalog,[synthetic]);
        Reject<IOException>(()=>VerifiedCopy.Run(tooLong,target),"fully escaped source too large");
        Require(previous.SetEquals(Directory.EnumerateFileSystemEntries(target)),"preflight failures leave no output");

        int JsonSize(object o)=>JsonSerializer.SerializeToUtf8Bytes(o,new JsonSerializerOptions{Encoder=ReceiptBudget.Encoder}).Length+1;
        var digest=new string('f',64);
        string? attribute=null;
        var verified=new {type="verified",source="",relative="",id=ulong.MaxValue,attribute,size=long.MaxValue,
            first=digest,second=digest,readback=digest,modifiedUtc=DateTimeOffset.MaxValue,previous=digest,
            localObservation=new string('A',32),identityNotice=""};
        var failed=new {type="failed",source="",relative="",id=ulong.MaxValue,attribute,size=long.MaxValue,
            first=digest,second=digest,readback=digest,reason=""};
        Require(JsonSize(verified)<=ReceiptBudget.DataFields && JsonSize(failed)<=ReceiptBudget.FailureFields &&
            JsonSize(new {type="folder",source="",relative="",id=ulong.MaxValue})<=ReceiptBudget.FolderFields,
            "worst fixed receipt fields");
        string fault=string.Concat(Enumerable.Repeat("\u0001😃异常\r\n",900));
        long none=0,spare=65536;
        string cap=ReceiptBudget.Reason(fault,ref none),detail=ReceiptBudget.Reason(fault,ref spare);
        Require(none==0 && detail.Length>cap.Length && spare<65536 && cap.EndsWith("已截短）") &&
            JsonEncodedText.Encode(cap,ReceiptBudget.Encoder).EncodedUtf8Bytes.Length<=ReceiptBudget.FailureText,
            "record even repeated long diagnostics");
        var strict=new UTF8Encoding(false,true);
        strict.GetByteCount(cap);strict.GetByteCount(detail);
        Console.WriteLine("PASS  receipt limits, escape lengths, temporary and final path bounds, no preflight residue");
    }

    static void CheckReceiptBudget(CopyPlan plan,CopyResult result)
    {
        var measured=ReceiptBudget.Measure(plan,default);
        var actual=new FileInfo(result.Manifest).Length;
        Require(actual<=measured.Bytes,"receipt bytes "+actual+" > "+measured.Bytes);
        using var journal=File.OpenRead(result.Manifest);
        var parsed=AuditReceipt.Read(journal,default,true);
        Require(parsed.Complete==result.Complete && parsed.Hash==result.ManifestSha256,"receipt comparison compatibility");
    }
}

using System.Text;
using System.Text.Json.Nodes;
using Apfs.Export;
namespace Apfs.Tests;

internal static partial class Suite
{
    static void AuditCases(string root,CopyResult good)
    {
        string[] original=File.ReadAllLines(good.Manifest);
        string Make(string title,string[] lines,string suffix="")
        {
            var dir=Directory.CreateDirectory(Path.Combine(root,"audit-"+title)).FullName;
            using var output=new FileStream(Path.Combine(dir,"核对记录.jsonl"),FileMode.CreateNew,FileAccess.Write);
            using var text=new StreamWriter(output,new UTF8Encoding(false));
            foreach(var line in lines)text.WriteLine(line);
            text.Write(suffix);
            return dir;
        }
        string Change(string title,int at,string field,JsonNode? value)
        {
            string[] lines=(string[])original.Clone();
            var row=JsonNode.Parse(lines[at])!;
            row[field]=value;
            lines[at]=row.ToJsonString();
            return Make(title,lines);
        }
        static int Verified(string row)=>row.Contains(@"""type"":""verified""",StringComparison.Ordinal)?1:0;
        int index=Array.FindIndex(original,line=>Verified(line)==1);
        int other=Array.FindIndex(original,index+1,line=>Verified(line)==1);
        var path=JsonNode.Parse(original[index])!["relative"]!.GetValue<string>();
        int k=0;
        foreach(string unsafeName in new[]{@"..\..\elsewhere","file:secret",@"\absolute",@"\\server\share",@"C:\windows",@".\item","file.","file ",@"dir\\item","dir/file",
            "con","AUX.jpg","com1","conin$","conout$.txt","lpt¹.txt","NUL .mov",@"Folder\PRN.EXE"})
            Reject<InvalidDataException>(()=>ArchiveAudit.Run(Change("redirect-"+k++,index,"relative",unsafeName)),"receipt path");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Change("duplicate",other,"relative",path.ToUpperInvariant())),"duplicate name");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Change("check",index,"second",new string('b',64))),"source mismatch");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Change("size",index,"size",-1)),"negative size");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Change("count",original.Length-1,"Verified",999)),"footer counter");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Change("planned",0,"bytes",12345)),"header counter");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Change("number",0,"format",77)),"unknown format");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Make("trailer",original,"unexpected")),"bytes after footer");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Make("extra",[..original,original[^1]])),"double footer");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(Make("line",[],new string('x',1048577))),"oversized row");
        Reject<InvalidDataException>(()=>ArchiveAudit.Run(good.Folder,new string('0',64)),"wrong trusted digest");
        Reject<OperationCanceledException>(()=>ArchiveAudit.Run(good.Folder,cancel:new CancellationToken(true)),"audit cancellation");
        string missing=Make("missing",original);
        var none=ArchiveAudit.Run(missing);
        Require(none is {Problems:15,VerifiedFiles:0,Complete:false,OriginalComplete:true} &&
            !Directory.EnumerateDirectories(missing).Any(),"missing files and folders never re-created");
        var crash=ArchiveAudit.Run(Make("crash",original[..^1],"{\"type\":\"en"));
        Require(crash is {HasEnd:false,OriginalComplete:false,Complete:false,Recorded:11},"torn final row");
        string changed=Make("changed",original);
        var before=Digest(Path.Combine(changed,"核对记录.jsonl"));
        int altered=0;
        foreach(var source in Directory.EnumerateFiles(Path.Combine(good.Folder,"文件"),"*",SearchOption.AllDirectories))
        {
            string dest=Path.Combine(changed,Path.GetRelativePath(good.Folder,source));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            byte[] content=File.ReadAllBytes(source);
            if(content.Length!=0 && altered<2)
            {
                if(altered++==0)content[0]^=1;
                else content=content[..^1];
            }
            using var f=new FileStream(dest,FileMode.CreateNew,FileAccess.Write);f.Write(content);
        }
        var reports=new List<AuditIssue>();
        var result=ArchiveAudit.Run(changed,onIssue:reports.Add);
        Require(result is {Problems:2,Complete:false,VerifiedFiles:9} && reports.Count==2 &&
            reports.Any(x=>x.Reason.Contains("SHA-256")) && reports.Any(x=>x.Reason.Contains("大小变化")),"same-length mismatch and truncation");
        Require(before==Digest(Path.Combine(changed,"核对记录.jsonl")),"read-only journal");
        string alias=Path.GetFullPath(Path.Combine(root,"..","..","junction-check","redirect"));
        if(Directory.Exists(alias))Reject<IOException>(()=>OutputDirectory.ForAudit(alias,default),"audit junction");
        Console.WriteLine("PASS  independent audit: missing, changed, truncated, duplicates, total mismatch, wrong fingerprint, unsafe paths and torn lines");
    }
}

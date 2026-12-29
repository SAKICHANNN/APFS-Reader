using Apfs.Mount;
using Apfs.Reader;
using System.Globalization;
using System.Text;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void MountLabelTests()
    {
        const string title="拾光档案";
        const string family="👨‍👩‍👧";
        const MountRole single=MountRole.Single,current=MountRole.Current,other=MountRole.Reference;
        string Label(MountRole role=single,bool en=false,bool snapshot=false,bool old=false,bool partial=false,
            ulong id=20,string name=title)=>MountLabel.ReadOnly(name,role,snapshot,old,partial,id,en);
        Require(Label()=="只读 · "+title && Label(current)=="当前只读 20 · "+title &&
            Label(other,old:true,id:16)=="对照旧版 16 · "+title,"Chinese read-only and comparison labels");
        Require(Label(en:true)=="Read-only · "+title && Label(other,true,true)=="Reference Snapshot 20 · "+title &&
            Label(current,true,old:true)=="Current History 20 · "+title &&
            Label(en:true,partial:true)=="Partial · "+title,"English hints precede user input");
        Require(Label(MountRole.EarlierLocal)=="早期版本只读 · "+title &&
            Label(MountRole.EarlierLocal,true)=="Earlier · Read-only · "+title &&
            Label(MountRole.EarlierLocal,true,name:"New"+new string('a',50)).StartsWith("Earlier · Read-only · New"),
            "an earlier local view has no misleading transaction ID");
        Require(MountLabel.Editable(title,false,true)=="Local edits · "+title &&
            MountLabel.Editable(title,false,false)=="本地改动 · "+title &&
            MountLabel.Editable(title,true,true)=="Writable · "+title &&
            MountLabel.Editable(title,true,false)=="写入 · "+title,"distinct storage modes");
        Require(Label(name:"e\u0301")=="只读 · é" && Label(name:"   .  ")=="只读 · APFS" &&
            Label(name:"a\u202eb\u200fc\n\\/?|<>*\":")=="只读 · a_b_c__________",
            "normalize for display, substitute unsafe characters, retain a useful fallback");
        Require(Label(name:"abc\ud800")=="只读 · abc�","no malformed UTF-16 in the drive label");
        string prefix=Label(name:"x")[..^1];
        int room=30-prefix.Length;
        foreach(string element in new[]{family,"🌅","🇯🇵","a\u0328\u0301\u0300","✈️"})
        {
            var clean=element.Normalize();
            for(int n=0;n<=clean.Length;n++)
            {
                string pad=new('x',room-n);
                Require(Label(name:pad+element)==prefix+pad+(n==clean.Length?clean:""),
                    "whole grapheme at the label boundary "+n);
            }
        }
        int checks=0;
        var strict=new UnicodeEncoding(false,false,true);
        foreach(bool english in new[]{false,true})
        foreach(var id in new[]{1UL,9999UL,1234567890123UL,ulong.MaxValue})
        foreach(bool snap in new[]{false,true})
        foreach(bool historical in new[]{false,true})
        foreach(bool partial in new[]{false,true})
        foreach(string volume in new[]{title,"",new string('x',300),family+title+family+title+family,"a\u2068\u2069"})
        {
            var values=new HashSet<string>();
            foreach(var role in new[]{single,current,other,MountRole.EarlierLocal})
            {
                string value=Label(role,english,snap,historical,partial,id,volume);
                Require(values.Add(value) && value.Length is >=1 and <=30 && value==value.Trim() &&
                    strict.GetByteCount(value)==2*value.Length && !value.EndsWith("·") &&
                    (role is single or MountRole.EarlierLocal || value.Contains(id.ToString(CultureInfo.InvariantCulture),StringComparison.Ordinal)),
                    "bounded name with intact role and transaction ID");
                checks++;
            }
        }

        // Exercise only the fixed invocation contract. Do not start a worker.
        var nonce=Guid.NewGuid();
        int pid=Environment.ProcessId==42?43:42;
        foreach(bool english in new[]{false,true})
        {
            string[] args=DriveController.WorkerArguments(nonce,pid,english).Split(' ');
            Require(DriveController.IsWorker(args) && DriveController.WorkerOptions(args)==(nonce,pid,english),
                "background mount language follows the launcher");
            foreach(var invalid in new string[][] { [..args,"zh"],[..args,"other"],[..args,""],[args[0],"en",args[2]],
                ["--demo",..args[1..]],[args[0],args[1],"0"],[args[0],args[1],"1.5"],[args[0],args[1],Environment.ProcessId.ToString()],
                [args[0],Guid.Empty.ToString("N"),args[2],"en"] })
                Require(DriveController.WorkerOptions(invalid)==null,"unrecognized worker arguments");
        }
        Console.WriteLine($"PASS {checks} drive labels, text boundaries and background language options without a mount");
    }
}

using Apfs.Core;
using Apfs.Export;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
namespace Apfs.Tests;

internal static partial class Suite
{
    sealed class SlowIndex(byte[] bytes):MemoryStream(bytes,false)
    {
        public override int Read(byte[] buffer,int offset,int count)=>base.Read(buffer,offset,Math.Min(count,7));
    }
    static byte[] RehashedIndex(string[] text)
    {
        byte[] body=Encoding.UTF8.GetBytes(string.Join('\n',text[..^1])+"\n");
        var end=JsonNode.Parse(text[^1])!;
        end["bodySha256"]=Convert.ToHexStringLower(SHA256.HashData(body));
        return [..body,..Encoding.UTF8.GetBytes(end.ToJsonString()+"\n")];
    }
    static void DamagedIndexes(SavedIndex saved)
    {
        var data=File.ReadAllBytes(saved.Path);
        // Pinned from the original DemoTimeline v1 writer. Exclude only the
        // timestamp-bearing header and the footer whose digest depends on it.
        int start=Array.IndexOf(data,(byte)10)+1;
        int end=Array.LastIndexOf(data,(byte)10,data.Length-2)+1;
        Require(Convert.ToHexStringLower(SHA256.HashData(data.AsSpan(start,end-start)))==
            "123652545a1646fc7c8b57846de6d7658c33644f8d4d873c84006cdf0481fddf","byte-exact legacy directory rows");
        using(var stream=new SlowIndex(data))
            Require(DirectoryIndex.Load(stream,saved.Sha256).Totals==saved.Totals,"short segmented index input");
        static void RejectFile(byte[] raw,string reason)
        {
            using var input=new MemoryStream(raw,false);
            Reject<InvalidDataException>(()=>DirectoryIndex.Load(input),reason);
        }
        foreach(int length in new[]{0,1,55,304,4097,data.Length-2,data.Length-1})
            RejectFile(data[..length],"incomplete index");
        RejectFile([..data,10],"trailing blank line");
        RejectFile([..data,..data],"two concatenated indexes");
        RejectFile([0xff,..data.AsSpan(1)],"invalid UTF-8");
        RejectFile(Encoding.UTF8.GetBytes("{"+new string('a',32768)+"}\n"),"oversized row");
        string[] lines=File.ReadAllLines(saved.Path,Encoding.UTF8);
        void Check(int row,Func<string,string> edit,bool recompute=true)
        {
            string[] text=lines.ToArray();
            text[row]=edit(text[row]);
            Require(text[row]!=lines[row],"change applied for index rejection");
            RejectFile(recompute?RehashedIndex(text):Encoding.UTF8.GetBytes(string.Join('\n',text)+"\n"),"malformed listing");
        }
        void Field(int row,string key,JsonNode? replacement)
        {
            Check(row,line=>
            {
                var item=JsonNode.Parse(line)!.AsObject();
                Require(item.ContainsKey(key),"index field exists");
                item[key]=replacement;
                return item.ToJsonString();
            });
        }
        Check(0,x=>x.Replace("拾光档案","新档案"),false);
        Check(0,x=>x.Replace("\"version\":1","\"version\":1,\"version\":1"));
        Check(0,x=>x.Replace("\"version\":1,",""));
        Field(0,"version",2);Field(0,"version",3);
        Check(3,x=>x[..^1]+",\"identityNotice\":null}");
        Check(0,x=>x[..^1]+",\"hostPath\":\"directory\"}");
        Check(2,x=>x.Replace("\"kind\":\"Folder\",",""));
        Check(2,x=>x.Replace("\"children\":3","\"children\":3,\"children\":3"));
        Field(0,"volume",Guid.Empty.ToString());
        Field(0,"version",0);Field(0,"volumeXid",0);Field(0,"volumeName",null);
        Field(0,"savedUtc","2024-08-08T01:02:03");Field(0,"spaceConsistent",false);
        Field(0,"unreachableFiles",-1);Field(0,"independentCandidates",1);Field(0,"zeroBytes",-1);
        Field(1,"parent",0);Field(1,"number",1);Field(1,"children",int.MaxValue);
        Field(2,"number",9);Field(2,"parent",1);Field(2,"children",-1);
        Field(2,"objectId",2);Field(2,"length",3);Field(2,"kind","broken");Field(2,"kind",0);
        Field(2,"name",null);Field(2,"problem","inconsistent");Field(2,"name",new string('a',241));
        Field(2,"unavailableAttributes",13);Field(2,"missingBranches",-1);
        Field(3,"name","旅行手记");Field(3,"original","旅行手记");Field(3,"original","bad/path");
        foreach(string invalid in new[]{"..","",@".\x","data:fork","name.","name ","con.exe","nul","bad\nname","/root","?",@"C:\temp"})
            Field(2,"name",invalid);
        Check(lines.Length-1,x=>x.Replace("\"entries\":15","\"entries\":14"),false);
        Check(lines.Length-1,x=>x.Replace("endOf","EndOf"),false);
        Check(lines.Length-1,x=>x.Replace("bodySha256","hash"),false);
        Check(lines.Length-1,x=>x.Replace("\"totals\":","\"totals\":null,\"totals\":"),false);
        string root=Path.GetDirectoryName(saved.Path)!;
        string scratch=Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(root)!,Guid.NewGuid().ToString("N"))).FullName;
        string first=AddMember(scratch,"copy.apfsindex",data);
        string second=Path.Combine(scratch,"other.apfsindex");
        Require(LocalHardLink(second,first,IntPtr.Zero),"duplicate index link fixture");
        Reject<IOException>(()=>DirectoryIndex.Open(second),"do not follow a hardlinked index");
        string offline=AddMember(scratch,"offline.apfsindex",data);
        File.SetAttributes(offline,FileAttributes.Offline);
        Reject<IOException>(()=>DirectoryIndex.Open(offline),"offline placeholder index refused");
        Reject<IOException>(()=>DirectoryIndex.Open(saved.Path+":ads"),"named stream refused");
        Require(DirectoryIndex.Label("x\n\u202e\u200fy")==@"x\u000A\u202E\u200Fy","visible name controls");
        Require(DirectoryIndex.Label("A\U000E0061\U0001F4F7B")==@"A\U000E0061"+ "\U0001F4F7B",
            "escape additional format characters without breaking supplemental glyphs");
        // Changing a label and recalculating the internal check is possible.
        // The digest retained independently must still reject the new bytes.
        string prefix=string.Join('\n',lines[..^1])+"\n";
        byte[] changed=Encoding.UTF8.GetBytes(prefix.Replace("拾光档案","其他卷"));
        var endNode=JsonNode.Parse(lines[^1])!;
        endNode["bodySha256"]=Convert.ToHexStringLower(SHA256.HashData(changed));
        byte[] altered=[..changed,..Encoding.UTF8.GetBytes(endNode.ToJsonString()+"\n")];
        using var unpinned=new MemoryStream(altered,false);
        var loaded=DirectoryIndex.Load(unpinned);
        Require(!loaded.Pinned && loaded.Origin.VolumeName=="其他卷" && loaded.Sha256!=saved.Sha256,"internal check claims no independent verification");
        unpinned.Position=0;
        Reject<InvalidDataException>(()=>DirectoryIndex.Load(unpinned,saved.Sha256),"separate expected digest rejects modified data");
        Console.WriteLine("PASS  malformed, tampered, unsigned, truncated, duplicate and nonlocal index cases");
    }
}

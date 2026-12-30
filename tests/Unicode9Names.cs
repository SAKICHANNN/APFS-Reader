using System.Security.Cryptography;
using System.Text;
using Apfs.Reader.Images;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void Unicode9Names()
    {
        string Fold(string s)=>Unicode9Name.CompareForm(s,true);
        Require(Fold("Maße")=="masse" && Fold("Μµμ")=="μμμ" && Fold("ＡZ")=="ａz","full default case fold");
        Require(Fold("Iİı")=="ii\u0307ı" && Fold("Σςσ")=="σσσ","language independent matching");
        Require(Fold("Ångström")==Fold("A\u030angstro\u0308m") &&
            Unicode9Name.CompareForm("Á",false)=="A\u0301","canonical equivalence and retained case");
        Require(Fold("한글")=="\u1112\u1161\u11AB\u1100\u1173\u11AF" && Fold("相册📷")=="相册📷" &&
            Fold("\U00010400")=="\U00010428","Hangul, Chinese and supplementary scalars");
        foreach(string invalid in new[]{"\uD800","\uDC01","\u0378","\uFFFF","\U0001F9D0","\U0001FAE0"})
        foreach(bool insensitive in new[]{false,true})
            Reject<InvalidDataException>(()=>Unicode9Name.CompareForm(invalid,insensitive),"unsupported Unicode 9 spelling");
        const CatalogNames folded=CatalogNames.Unicode9Folded;
        ImageTreeRecord Link(string name)=>new(ImageTree.DirectoryKey(2,name,folded),[1]);
        Reject<InvalidDataException>(()=>ImageTree.Plan(ImageTreeKind.Catalog,[Link("Maße"),Link("MASSE")],
            names:folded),"full fold collides");
        Reject<InvalidDataException>(()=>ImageTree.Plan(ImageTreeKind.Catalog,[Link("Á"),Link("a\u0301")],
            names:folded),"canonical caseless collision");
        Reject<InvalidDataException>(()=>ImageTree.Plan(ImageTreeKind.Catalog,[Link("Å")],
            standalone:true,names:folded),"no bytewise collision fallback");
        Reject<InvalidDataException>(()=>ImageTree.Plan(ImageTreeKind.ExtentRef,[],names:folded),
            "no case mode on extent trees");
        Reject<InvalidDataException>(()=>ImageTree.DirectoryKey(2,"\U0001FAE0",folded),"new code point");
        Require(!Unicode9Name.Assigned(-1) && !Unicode9Name.Assigned(0x110000),"scalar boundaries");
        Console.WriteLine("PASS  Unicode 9.0 filename comparisons");
    }

    // Read only the three pinned data files on stdin. The generator supplies
    // them in this exact order. No arbitrary path or invocation of a shell.
    public static void Unicode9Vectors()
    {
        Unicode9Names();
        using var stream=Console.OpenStandardInput();
        string[] Input(int bytes,string expected)
        {
            var data=new byte[bytes];
            stream.ReadExactly(data);
            Require(Convert.ToHexStringLower(SHA256.HashData(data))==expected,"pinned Unicode input");
            return Encoding.UTF8.GetString(data).Split('\n',StringSplitOptions.RemoveEmptyEntries);
        }
        var points=Input(1686443,"68dfc414d28257b9b5d6ddbb8b466c768c00ebdf6cbf7784364a9b6cad55ee8f");
        var folding=Input(78161,"37d40cf8c2c35637f4a04e746814e1fc4eb764c272bed9238a87ee96a4866857");
        var normalization=Input(2517385,"2d48d848656b3cf889df59980ab13551988950c4ca8c5190a17c691a17f8b9bb");
        Require(stream.ReadByte()==-1,"Unicode input length");
        static int Code(string s)=>Convert.ToInt32(s.Trim(),16);
        static string StringOf(string s)=>string.Concat(s.Trim().Split(' ').Select(hex=>char.ConvertFromUtf32(Code(hex))));
        var assigned=new bool[0x110000];
        int start=-1;
        foreach(var line in points)
        {
            var cols=line.Split(';');
            int cp=Code(cols[0]);
            if(cols[1].EndsWith(", First>",StringComparison.Ordinal))start=cp;
            else
            {
                if(start<0)start=cp;
                if(cols[2]!="Cs")Array.Fill(assigned,true,start,cp-start+1);
                start=-1;
            }
        }
        Dictionary<int,string> changes=[];
        foreach(var raw in folding)
        {
            var cols=raw.Split('#')[0].Split(';');
            if(cols.Length>=3 && cols[1].Trim() is "C" or "F")changes.Add(Code(cols[0]),StringOf(cols[2]));
        }
        var result=new StringBuilder();
        int scalars=0;
        for(int cp=0;cp<assigned.Length;cp++)
        {
            Require(Unicode9Name.Assigned(cp)==assigned[cp],"assigned range boundary");
            if(!assigned[cp])continue;
            Unicode9Name.AppendFolded(result.Clear(),new Rune(cp));
            string expected=changes.TryGetValue(cp,out var value)?value:char.ConvertFromUtf32(cp);
            Require(result.ToString()==expected,"full Unicode fold");
            scalars++;
        }
        int rows=0;
        foreach(string raw in normalization)
        {
            string line=raw.Split('#')[0].Trim();
            if(line.Length==0 || line[0]=='@')continue;
            var columns=line.Split(';').Take(5).Select(StringOf).ToArray();
            for(int i=0;i<5;i++)
                Require(Unicode9Name.CompareForm(columns[i],false)==columns[i<3?2:4],"canonical decomposition");
            rows++;
        }
        Require(rows>18000 && changes.Count==1401,"complete Unicode reference set");
        Console.WriteLine($"PASS  {assigned.Length} code points, {scalars} assigned scalars, {changes.Count} mappings, {rows} normalization rows");
    }
}

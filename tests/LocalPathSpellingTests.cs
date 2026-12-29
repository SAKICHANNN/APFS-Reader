using Apfs.Core;
using Apfs.Export;
using System.Security.Cryptography;
using System.Text;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void LocalPathSpellingTests(string tmp,byte[] image)
    {
        using var source=new BufferSource(image);
        var cat=Open(source);
        var first=cat.Find("欢迎使用.txt")!;
        var bytes=Contents(cat,first.Path);
        var home=Directory.CreateDirectory(Path.Combine(tmp,"local-path-spelling")).FullName;
        string At(string relative)=>Path.Combine(home,relative);
        static void Put(string path,byte[] data)
        {
            using var stream=new FileStream(path,FileMode.CreateNew);
            stream.Write(data);
        }
        Directory.CreateDirectory(At("branch"));
        Directory.CreateDirectory(At("album"));
        Put(At("C.jpg"),bytes);
        Put(At(Path.Combine("album",first.Name)),bytes);
        string hash=Convert.ToHexStringLower(SHA256.HashData(bytes));
        Put(At("SHA256SUMS"),Encoding.UTF8.GetBytes($"{hash}  C.jpg\n"));

        // Exact names and directory navigation stay valid. Only the spelling
        // supplied to the public API varies, never the backing test files.
        foreach(string file in new[]{"C.jpg",@".\C.jpg",@"branch\..\C.jpg","branch/../C.jpg"})
        {
            var plan=LocalReview.Preview(cat,first,At(file));
            Require(plan.Eligible==1 && plan.LocalPath==At("C.jpg"),"ordinary file navigation "+file);
        }
        foreach(string folder in new[]{"album",@"album\","album/",@"album\.",@".\album",@"branch\..\album"})
        {
            var plan=LocalReview.Preview(cat,cat.Root,At(folder));
            Require(plan.Eligible==1 && plan.LocalPath==At("album"),"ordinary folder navigation "+folder);
        }
        Require(DigestList.Open(At(@"branch\..\SHA256SUMS")).Entries.Single().Sha256==hash,
            "ordinary digest list navigation");

        // Collect all aliases so a failure explains which spellings survived
        // normalization, including parent names that '..' would erase.
        List<string> failures=[];
        int cases=0;
        void Invalid(string scope,string relative,Action<string> inspect)
        {
            cases++;
            long reads=source.Reads;
            string label=$"{scope} [{relative}]";
            try
            {
                inspect(At(relative));
                failures.Add(label+" accepted");
            }
            catch(ArgumentException)
            {
                if(source.Reads!=reads)failures.Add(label+" read the source before rejection");
            }
            catch(IOException ex){failures.Add(label+" threw "+ex.GetType().Name);}
        }
        void FileCase(string path)=>Invalid("file",path,p=>LocalReview.Preview(cat,first,p));
        void FolderCase(string path)=>Invalid("folder",path,p=>LocalReview.Preview(cat,cat.Root,p));
        void ListCase(string path)=>Invalid("list",path,p=>DigestList.Open(p));
        foreach(string suffix in new[]{" ","."," . "})
        {
            FileCase("C.jpg"+suffix);
            FolderCase("album"+suffix);
            FolderCase("album"+suffix+@"\");
            ListCase("SHA256SUMS"+suffix);
            FileCase("album"+suffix+@"\"+first.Name);
            FileCase("branch"+suffix+@"\..\C.jpg");
            FolderCase("branch"+suffix+"/../album");
            ListCase("branch"+suffix+@"\..\SHA256SUMS");
        }
        foreach(string suffix in new[]{@"\","/",@"\.","/."})FileCase("C.jpg"+suffix);
        Require(failures.Count==0,"reject ambiguous Windows paths before normalization\n"+string.Join('\n',failures));
        Console.WriteLine($"PASS  {cases} ambiguous path spellings rejected, ordinary names and navigation preserved");
    }
}

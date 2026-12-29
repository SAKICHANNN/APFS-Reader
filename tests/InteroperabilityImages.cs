using Apfs.Reader.Images;
using System.Security.Cryptography;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Only for the optional external reader check. No caller-controlled
    // destination or source, physical device, drive letter or Explorer.
    public static void InteroperabilityImages(string root)
    {
        string name="interop-"+Guid.NewGuid().ToString("N");
        string folder=Directory.CreateDirectory(Path.Combine(root,"scratch",name)).FullName;
        void Save(string id,byte[] bytes)
        {
            var digest=Convert.ToHexString(SHA256.HashData(bytes));
            string file=Path.Combine(folder,id+".apfs");
            using(var output=new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            using var check=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);
            Require(check.Length==bytes.Length && Convert.ToHexString(SHA256.HashData(check))==digest,
                "independent test input "+id);
            Console.WriteLine($"INTEROP  {name} {id} {bytes.Length} {digest}");
        }
        void Export(string id,FreshImage image)
        {
            var data=new byte[checked((int)image.Length)];
            image.Read(0,data);
            // Only the local export has a bound journal. StandaloneNames
            // checks its generated catalog and file bytes directly.
            if(id=="local")image.VerifyWorkspace();
            Save(id,data);
        }
        var native=new LabCycle(4,[
            new(2,"Archive",null),new(16,"收件箱",null),new(2,"empty.txt",[]),
            new(16,"note.txt","checkpoint two\n"u8.ToArray()),
            new(17,"clip.bin",Enumerable.Range(0,65539).Select(i=>(byte)((i*31+3)%251)).ToArray())
        ]);
        Save("transaction",native.Snapshot(LabCycleStage.Clean));
        StandaloneNames(image=>Export("siblings",image));
        LocalScaleTests(root,image=>Export("local",image));
    }
}

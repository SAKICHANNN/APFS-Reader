using System.Security.Cryptography;
using System.Text.Json;
using Apfs.Core;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabChunkExport(string root)=>CycleCases.ExportRevisions(root);

    static partial class CycleCases
    {
        // Explicit standalone export of synthetic data only, for independent
        // validators. No destination or source name is accepted from callers.
        internal static void ExportRevisions(string root)
        {
            string project=Environment.CurrentDirectory;
            Require(root=="artifacts" && DriverLabLocation.Allowed(project) &&
                typeof(Suite).Assembly.Location.StartsWith(Path.Combine(project,"tests","bin")+
                Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase),"own checkout only");
            using var art=new InputPath(Path.Combine(project,root));
            using var scratch=new InputPath(Directory.CreateDirectory(Path.Combine(art.Folder,"scratch")).FullName);
            string path=Path.Combine(scratch.Folder,"fresh-apfs-"+Guid.NewGuid().ToString("N"));
            if(!CreateCycleDirectory(path,0))throw new IOException("New test folder required.");
            using var target=new InputPath(path);
            Console.WriteLine("FRESH  "+Path.GetFileName(path));
            foreach((int mib,int last) in new[]{(192,82),(512,9),(1024,11),(4096,18),(16384,9),(65536,9)})
            {
                var current=ChunkVolumeCases.Create(mib);
                try
                {
                    for(int xid=2;xid<=last;xid++)
                    {
                        var next=ChunkVolumeCases.Next(current,xid);
                        current.Dispose();
                        current=next;
                    }
                    Require(current.Verify(current.View)==current.Verification,"full export readback");
                    string name=$"revision-{mib}-{last}.apfsvec";
                    using var output=new FileStream(Path.Combine(target.Folder,name),FileMode.CreateNew,
                        FileAccess.ReadWrite,FileShare.None);
                    var result=LabChunkVector.Export(current.View,output);
                    output.Flush(true);
                    output.Position=0;
                    Require(output.Length==result.Bytes && result.Length==(long)mib<<20 &&
                        Convert.ToHexString(SHA256.HashData(output))==result.PackageSha256,"durable vector");
                    string receipt=JsonSerializer.Serialize(new{name,result,current.Verification});
                    Console.WriteLine(receipt);
                    using var log=new FileStream(Path.Combine(target.Folder,name+".json"),FileMode.CreateNew,
                        FileAccess.Write,FileShare.None);
                    log.Write(System.Text.Encoding.UTF8.GetBytes(receipt));
                    log.Flush(true);
                }
                finally{current.Dispose();}
            }
            Console.WriteLine("PASS  6 sealed synthetic volume exports");
        }
    }
}

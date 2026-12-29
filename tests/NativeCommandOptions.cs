using System.Reflection;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Only construct the parser. Never dispatch a command or look up a letter.
    public static void NativeCommandOptions()
    {
        int before=count;
        string root=Environment.CurrentDirectory;
        var cli=Assembly.LoadFrom(Path.Combine(root,"src","Cli","bin","Release","net10.0-windows","apfs.dll"));
        var options=cli.GetType("Apfs.Cli.Options",true)!;
        string target=Path.Combine(root,"artifacts","scratch",Guid.NewGuid().ToString("N"));
        void Check(int size,bool disk,bool supported)
        {
            string path=target+(disk?".img":".apfs");
            string[] args=["new-drive","--size-mib",size.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--to",path,"--drive","T"];
            if(disk)args=[..args,"--disk-image"];
            try
            {
                var parsed=Activator.CreateInstance(options,[args]);
                Require(supported && options.GetMethod("Number")!.Invoke(parsed,["size-mib"]) is ulong value &&
                    value==(ulong)size && options.GetMethod("Get")!.Invoke(parsed,["to"]) as string==path,
                    "size and target passed intact to the command");
            }
            catch(TargetInvocationException ex) when(!supported && ex.InnerException is ArgumentException)
            {
                count++;
            }
            Require(!File.Exists(path) && !File.Exists(NativeVolumes.WorkspacePath(path)),
                "parse without any output");
        }
        foreach(int size in new[]{4,16,64,128,192,512,1024,4096,16384,65536})
        {
            Check(size,false,true);
            Check(size,true,true);
        }
        foreach(int size in new[]{4095,4097,16383,16385,65535,65537,131072,int.MaxValue})Check(size,true,false);
        foreach(int size in new[]{16383,16385,65535,65537,131072,int.MaxValue})Check(size,false,false);
        Console.WriteLine($"PASS  {count-before} native command checks without dispatch");
    }
}

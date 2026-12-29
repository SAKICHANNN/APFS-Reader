using System;
using System.IO;

// Test binaries only. Production code never consults these variables.
// A test checkout is explicitly selected, offline and on local NTFS.
internal static class DriverLabLocation
{
    const string RootVariable="APFS_LAB_CHECKOUT";
    const string Offline="APFS_BUILD_OFFLINE";
    const FileAttributes Redirected=FileAttributes.ReparsePoint | FileAttributes.Offline |
        (FileAttributes)0x40000 | (FileAttributes)0x400000;

    // No image creation or mount. Run in an isolated test process.
    public static void Check()
    {
        string root=Environment.CurrentDirectory;
        if(!Allowed(root,dedicated:true) || Allowed(Path.Combine(root,"child")) ||
            Allowed(root+Path.DirectorySeparatorChar) || Allowed(Path.GetPathRoot(root)!) ||
            Allowed(Path.Combine(root,"tests","..")) || Allowed("relative"))
            throw new InvalidOperationException("Unexpected test checkout.");
        string? selected=Environment.GetEnvironmentVariable(RootVariable);
        string? offline=Environment.GetEnvironmentVariable(Offline);
        try
        {
            Environment.SetEnvironmentVariable(RootVariable,null);
            if(Allowed(root))throw new InvalidOperationException("Missing checkout accepted.");
            Environment.SetEnvironmentVariable(RootVariable,Path.Combine(root,"other"));
            if(Allowed(root))throw new InvalidOperationException("Foreign checkout accepted.");
            Environment.SetEnvironmentVariable(RootVariable,root);
            Environment.SetEnvironmentVariable(Offline,"0");
            if(Allowed(root))throw new InvalidOperationException("Online checkout accepted.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(RootVariable,selected);
            Environment.SetEnvironmentVariable(Offline,offline);
        }
        Console.WriteLine("PASS driver test checkout");
    }

    public static bool Allowed(string project,bool dedicated=false)
    {
        if(!OperatingSystem.IsWindows() || string.IsNullOrEmpty(project) ||
            !Path.IsPathFullyQualified(project) || Environment.GetEnvironmentVariable(Offline)!="1" ||
            !string.Equals(Environment.GetEnvironmentVariable(RootVariable),project,StringComparison.Ordinal))
            return false;
        try
        {
            if(Path.GetPathRoot(project) is not {Length:3} root || project.Length<=3 ||
                !char.IsAsciiLetter(root[0]) || root[1]!=':' || root[2]!='\\' ||
                Path.GetFullPath(project)!=project || Path.EndsInDirectorySeparator(project) ||
                project.AsSpan(3).Contains(':'))return false;
            var drive=new DriveInfo(root);
            if(drive.DriveType!=DriveType.Fixed || drive.DriveFormat!="NTFS")return false;
            var parent=root;
            foreach(var component in project[3..].Split('\\'))
            {
                if(component.Length==0 || component.EndsWith('.') || component.EndsWith(' '))return false;
                parent=Path.Combine(parent,component);
                if((File.GetAttributes(parent)&(Redirected|FileAttributes.Directory))!=FileAttributes.Directory)
                    return false;
            }
            string assembly=typeof(DriverLabLocation).Assembly.Location;
            if(!assembly.StartsWith(Path.Combine(project,"tests","bin")+"\\",StringComparison.OrdinalIgnoreCase) &&
               !assembly.StartsWith(Path.Combine(project,"checks","bin")+"\\",StringComparison.OrdinalIgnoreCase))
                return false;
            // Both normal and dedicated probes require the same explicit binding.
            if(!Marker(project,"ApfsReader.slnx") || !Marker(project,"Directory.Build.props"))return false;
            return !dedicated || Environment.CurrentDirectory==project;
        }
        catch(Exception e) when(e is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    static bool Marker(string root,string name)=>
        (File.GetAttributes(Path.Combine(root,name))&(Redirected|FileAttributes.Directory))==0;
}

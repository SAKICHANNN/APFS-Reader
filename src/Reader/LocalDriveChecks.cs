using System.Security.Cryptography;
using System.Text;
using Apfs.Core;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Reader;

/// <summary>Optional per-user checks for clean local drive disconnects.
/// A trusted check still has to match the complete workspace before editing.
/// No workspace, starter, path or volume label is copied into the record.</summary>
public sealed class LocalDriveChecks
{
    internal const string Folder="APFS Reader Checks";
    readonly string profile;

    internal LocalDriveChecks(string profile)=>this.profile=profile;

    public static LocalDriveChecks ThisComputer()=>new(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData,Environment.SpecialFolderOption.DoNotVerify));

    internal static string Prefix(string workspace)
    {
        // Spelling only. Do not follow the path or inspect adjacent files.
        _=LocalDrives.StarterPath(workspace);
        return "local-v1-"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(workspace)))+"-";
    }

    /// <summary>Null means no check is stored here for this exact path.
    /// An unavailable, incomplete or inconsistent store throws instead.</summary>
    public ImageWorkspaceReceipt? Recall(string workspace,CancellationToken cancel=default)=>
        WorkspaceFileGuard.ComputerCheck(profile,workspace,null,null,cancel);

    /// <summary>Call only for a local session started and stopped by this
    /// manager. An old or competing session cannot replace a newer check.</summary>
    public void Remember(string workspace,string opening,DriveStatus started,DriveStatus ended,
        CancellationToken cancel=default)
    {
        ArgumentNullException.ThrowIfNull(started);
        ArgumentNullException.ThrowIfNull(ended);
        cancel.ThrowIfCancellationRequested();
        var request=LocalDrives.Connection(workspace);
        if(opening is not {Length:64} || !opening.All(char.IsAsciiHexDigit) || opening.All(c=>c=='0') ||
            !LocalDrives.Ready(request,started) || !DriveController.ValidReceipt(started,false) ||
            started.Errors!=0 || started.WorkspaceName!=Path.GetFileName(workspace) ||
            !DriveController.SameConnection(started,ended) || !LocalDrives.Ready(request,ended) ||
            ended.WorkspaceGeneration<started.WorkspaceGeneration || ended.WorkspaceBytes<started.WorkspaceBytes)
            throw new InvalidOperationException("The local drive session changed. Keep your last check.");
        var receipt=ImageWorkspaceReceipt.Capture(ended);
        bool unchanged=started.WorkspaceGeneration==ended.WorkspaceGeneration;
        if(unchanged!=(started.WorkspaceBytes==ended.WorkspaceBytes) ||
            unchanged!=string.Equals(receipt.WorkspaceSha256,opening,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The local drive revision and its check disagree.");
        _=WorkspaceFileGuard.ComputerCheck(profile,workspace,opening.ToUpperInvariant(),receipt,cancel);
    }
}

internal sealed partial class WorkspaceFileGuard
{
    const int CheckLimit=4096;

    static InvalidDataException ComputerCheckError()=>new("The saved checks are inconsistent. Choose the last check you saved separately.");

    // One private directory in the current user's local profile. Only an
    // explicit save can create it. Never substitute the working directory.
    internal static ImageWorkspaceReceipt? ComputerCheck(string profile,string workspace,string? opening,
        ImageWorkspaceReceipt? next,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        string prefix=LocalDriveChecks.Prefix(workspace);
        if(string.IsNullOrWhiteSpace(profile) || profile.Length<=3 || Path.EndsInDirectorySeparator(profile))
            throw new IOException("A local profile folder is unavailable.");
        var held=new List<SafeFileHandle>();
        try
        {
            string directory=Path.Join(profile,LocalDriveChecks.Folder);
            string leaf=Path.Join(profile,"APFS.apfscheck");
            var (current,volume)=PinParents(leaf,Components(leaf,Suffix(ReceiptKind.Workspace)),held);
            CheckImageParent(held[^1]);
            string folder=Path.Combine(current,LocalDriveChecks.Folder);
            bool present=WindowsInput.RequireLocal(folder[4..],true,true,allowAbsent:true);
            if(!present && next==null)return null;
            cancel.ThrowIfCancellationRequested();
            var handle=Relative(held[^1],LocalDriveChecks.Folder,present?Mode.Parent:Mode.NewCheckFolder);
            held.Add(handle);
            var key=Confirm(handle,folder,true,volume).Key;
            CheckImageParent(handle);
            WindowsInput.RequireLocal(folder[4..],true,true);
            return WalkChecks(directory,folder,key,prefix,opening,next,cancel);
        }
        finally
        {
            for(int i=held.Count-1;i>=0;i--)held[i].Dispose();
        }
    }

    static ImageWorkspaceReceipt? WalkChecks(string directory,string pinned,FileKey key,string prefix,
        string? opening,ImageWorkspaceReceipt? next,CancellationToken cancel)
    {
        // A sequence and the prior receipt digest bind each name. Two
        // managers seeing the same tip select the same exclusive next name.
        // Keep old records intact and never search backwards for a match.
        const string suffix=".apfscheck";
        var names=new List<string>();
        foreach(string path in Directory.EnumerateFileSystemEntries(pinned,prefix+"*"))
        {
            cancel.ThrowIfCancellationRequested();
            if(names.Count>=CheckLimit)throw ComputerCheckError();
            names.Add(Path.GetFileName(path));
        }
        names.Sort(StringComparer.Ordinal);
        ImageWorkspaceReceipt? latest=null;
        string Name(int index)=>prefix+index.ToString("X8")+"-"+(latest?.WorkspaceSha256??new string('0',64))+suffix;
        var seen=new HashSet<string>(StringComparer.Ordinal);
        for(int i=0;i<names.Count;i++)
        {
            if(names[i]!=Name(i))throw ComputerCheckError();
            string path=Path.Join(directory,names[i]);
            latest=ImageWorkspaceReceipt.Decode(ReadReceipt(path,ReceiptKind.Workspace,cancel,key));
            if(!seen.Add(latest.WorkspaceSha256))throw ComputerCheckError();
        }
        cancel.ThrowIfCancellationRequested();
        if(next==null || latest?.WorkspaceSha256==next.WorkspaceSha256)return latest;
        if(names.Count==CheckLimit || latest!=null && latest.WorkspaceSha256!=opening ||
            seen.Contains(next.WorkspaceSha256))throw ComputerCheckError();
        SaveImageCheck(Path.Join(directory,Name(names.Count)),next,cancel,key);
        return next;
    }
}

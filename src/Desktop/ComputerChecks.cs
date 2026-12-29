using Apfs.Reader;

namespace Apfs.Desktop;

internal sealed record ComputerCheckOperations(
    Func<string,CancellationToken,ImageWorkspaceReceipt?> Read,
    Action<string,string,DriveStatus,DriveStatus> Save)
{
    internal static ComputerCheckOperations Local {get;}=new(
        (path,cancel)=>LocalDriveChecks.ThisComputer().Recall(path,cancel),
        (path,digest,started,ended)=>LocalDriveChecks.ThisComputer().Remember(path,digest,started,ended));
}

public partial class DriveCenter
{
    internal ComputerCheckOperations CheckOps {get;init;}=ComputerCheckOperations.Local;
    readonly HashSet<string> checksHere=new(StringComparer.Ordinal);

    // Only the manager that started a checked local session has the full
    // paths and trusted opening digest. Never infer them from card labels.
    internal async Task<(bool Captured,bool? Saved)> EndImageSession(DriveStatus ended)
    {
        bool opted=localSessions.TryGetValue(ended.SessionId,out var owned) && owned.Remember;
        bool captured=RememberFinal(ended);
        if(!opted)return (captured,null);
        if(!captured || !ended.LocalDrive || owned.Inputs.Expected is not {} digest ||
            ended.WorkspaceSha256 is not {} latest || ended.NeedsAttention)return (captured,false);
        try
        {
            Say(DriveText.SavingCheck);
            await Task.Run(()=>CheckOps.Save(owned.Inputs.Workspace,digest,owned.Start,ended));
            checksHere.Add(latest);
            exportedChecks.Add(latest);
            return (true,true);
        }
        catch(Exception)
        {
            // The drive already disconnected. Keep the manual save action
            // and unsaved-check warning available even if the profile failed.
            return (true,false);
        }
    }

    internal static string CheckOutcome(string outcome,bool? saved)=>saved switch
    {
        true=>outcome+" "+LocalDriveText.SavedHere,
        false=>LocalDriveText.ManualCheck+" "+outcome,
        _=>outcome
    };
}

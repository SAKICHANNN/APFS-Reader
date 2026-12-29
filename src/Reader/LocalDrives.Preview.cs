using Apfs.Core;

namespace Apfs.Reader;

public static partial class LocalDrives
{
    /// <summary>
    /// Project a disconnected local drive into a read-only APFS session.
    /// Pass the last clean check, or explicitly pass null for inspection
    /// without evidence of freshness. No image, receipt or drive is created.
    /// The session owns both input handles. Dispose it before resuming edits.
    /// </summary>
    public static Session OpenReadOnly(string workspace,string? expectedWorkspace,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)=>OpenPreview(workspace,expectedWorkspace,cancel,progress,progress);

    /// <summary>Read one committed step of a disconnected local drive.
    /// The check must cover the complete current workspace, including all
    /// later steps. This never rolls back the drive or writes a new copy.</summary>
    public static Session OpenEarlierReadOnly(string workspace,string expectedWorkspace,long generation,
        CancellationToken cancel=default,IProgress<ScanProgress>? progress=null)=>
        OpenPreview(workspace,expectedWorkspace,cancel,progress,progress,generation);

    static Session OpenPreview(string workspace,string? expectedWorkspace,CancellationToken cancel,
        IProgress<ScanProgress>? progress,IProgress<ScanProgress>? recheck,long? earlierGeneration=null)
    {
        // After preparation, cancellation of a progress window must not
        // invalidate the file reader retained by the active session.
        using var opening=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var token=opening.Token;
        var plan=NativeImages.PreparePreview(workspace,expectedWorkspace,token,progress,earlierGeneration);
        try
        {
            plan.Verify(token,recheck);
            opening.Dispose(); // detach before the last cancellation check
            token.ThrowIfCancellationRequested();
            cancel.ThrowIfCancellationRequested();
            var source=new LocalPreviewSource(plan,expectedWorkspace!=null);
            return new Session(source,Path.GetFileName(workspace),workspace);
        }
        catch{plan.Dispose();throw;}
    }

    internal static async Task<Session> OpenPreviewAsync(string workspace,string? expected,
        Func<string,Task> report,CancellationToken cancel,long? earlierGeneration=null)
    {
        Session? opened=null;
        try
        {
            await NativeVolumes.DuringPreparation(report,cancel,(meter,token)=>
                opened=OpenPreview(workspace,expected,token,meter.Journal(false),meter.Journal(true),earlierGeneration))
                .ConfigureAwait(false);
            return opened??throw new InvalidDataException("The preview did not open.");
        }
        catch
        {
            // A late cancellation or failed progress send can race the
            // successful open. The caller has no session to dispose yet.
            opened?.Dispose();
            throw;
        }
    }
}

// Keep only an ISource between the viewer and the projection. Its journal
// handle has read access alone. Serialize calls because journal reads share
// one file position. No synthesized image bytes are persisted or trusted
// as evidence of a previous disconnect.
internal sealed class LocalPreviewSource(NativeImages.PreparedWorkspace plan,bool verified):ISource
{
    readonly object gate=new();
    bool disposed;
    volatile bool failed;
    internal bool Failed=>failed;
    internal bool Verified=>verified;
    internal long? EarlierGeneration {get;}=plan.EarlierGeneration;
    internal string? ComparedDigest=>verified?plan.Receipt.Sha256:null;
    public long Length=>plan.Image.Length;

    public void Read(long offset,Span<byte> destination)
    {
        lock(gate)
        {
            try
            {
                ObjectDisposedException.ThrowIf(disposed,this);
                if(failed)throw new IOException("The local preview is no longer readable.");
                plan.Image.Read(offset,destination);
            }
            catch
            {
                failed=true;
                destination.Clear();
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;
            disposed=true;
            plan.Dispose();
        }
    }
}

public sealed partial class Session
{
    internal string? LocalPreviewDigest=>(source as LocalPreviewSource)?.ComparedDigest;
    public bool IsLocalPreview=>source is LocalPreviewSource;
    /// <summary>Selected earlier step, or null for the current view and other sources.</summary>
    public long? LocalPreviewGeneration=>(source as LocalPreviewSource)?.EarlierGeneration;
    /// <summary>The complete local drive matched the supplied check. See
    /// LocalPreviewGeneration to distinguish a prior step from the latest.</summary>
    public bool LocalPreviewChecked=>source is LocalPreviewSource{Verified:true} && !Failed && !disposed;
}

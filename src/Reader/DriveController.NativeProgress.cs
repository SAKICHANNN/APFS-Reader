using static Apfs.Reader.DrivePipe;

namespace Apfs.Reader;

/// <summary>Advisory disconnect stages only. A stage cannot confirm a save.</summary>
public enum NativeSaveStep { CheckingFiles,VerifyingImage,WaitingForDeviceEdits }

public static partial class DriveController
{
    const string NativeUpdates="workspace-sha256-v1+native-steps-v1";
    const string NativeStep="native-step";

    /// <summary>
    /// Disconnect with optional updates for native images and local device edits.
    /// The same final receipt, process and session checks apply to all workers.
    /// </summary>
    public static Task<DriveStatus> DetachWithProgressAsync(DriveStatus expected,
        IProgress<NativeSaveStep> progress,CancellationToken cancel=default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(progress);
        return DetachCoreAsync(expected,cancel,progress);
    }

    // Do not change the query, admission or device confirmation deadlines.
    // The largest flat stage can require four times the reads of a 16 GiB
    // image. This is a bounded wait, independent of progress messages.
    internal static TimeSpan FinalWait(DriveStatus? expected)
    {
        if(expected?.DeviceWorkspace!=null)return TimeSpan.FromMinutes(15);
        if(expected?.NativeTargetName==null)return TimeSpan.FromSeconds(15);
        if(expected.Capacity==64L<<30)return TimeSpan.FromHours(1);
        // An existing image also rereads the pinned source. Leave time for
        // both complete checks even if the seed was almost entirely empty.
        if(expected.NativeExistingSha256!=null && expected.Capacity>512L<<20)
            return expected.Capacity>=16L<<30?TimeSpan.FromHours(1):TimeSpan.FromMinutes(15);
        return FreshImageFile.SeedAllowance(expected.Capacity)>0?
            TimeSpan.FromMinutes(15):TimeSpan.FromMinutes(2);
    }

    internal static Message DetachCommand(DriveStatus expected,bool updates)
    {
        var plain=DetachRequest(expected);
        return updates && expected is {ReadOnly:false,NativeTargetName:not null,DeviceWorkspace:null}?
            plain with{Text=NativeUpdates}:plain;
    }

    // The new request uses the existing optional Text field. Older workers
    // can still return the one terminal reply, without intermediate frames.
    internal static bool WantsNativeSteps(Message command,DriveStatus active)
    {
        if(command.Text!=NativeUpdates)return false;
        if(command.Status is not {} requested || command!=DetachCommand(requested,true) ||
            active.NativeTargetName==null || active.SessionId==Guid.Empty || !SameDrive(requested,active))
            throw new InvalidDataException("Unexpected native save request.");
        return true;
    }

    internal static Message CheckingFiles(Guid id)=>new(NativeStep,id,Text:"files");
    static Message VerifyingImage(Guid id)=>new(NativeStep,id,Text:"verify");

    // Drain has already sealed admission. Loss of the manager or a failed
    // progress write cannot interrupt verification and close on the worker.
    internal static async Task NotifyVerifyingAsync(Stream pipe,Guid id)
    {
        try
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Send(pipe,VerifyingImage(id),timeout.Token).ConfigureAwait(false);
        }
        catch(Exception){ /* A broken notification channel cannot cancel a sealed drive. */ }
    }

    static void ReportDisconnect(IProgress<NativeSaveStep>? progress,NativeSaveStep step)
    {
        // A display callback cannot discard a pending receipt.
        try{progress?.Report(step);}catch(Exception){ }
    }

    internal static async Task<Message> ReadDetachReply(Stream pipe,Message sent,
        IProgress<NativeSaveStep>? progress,CancellationToken cancel)
    {
        var reply=await Receive(pipe,cancel).ConfigureAwait(false);
        if(reply.Kind!=NativeStep)return reply;
        if(progress==null || sent.Text!=NativeUpdates || sent.Id==Guid.Empty ||
            sent.Status is not {} s || sent!=DetachCommand(s,true) || reply!=CheckingFiles(sent.Id))
            throw new InvalidDataException("Unexpected native save notice.");
        ReportDisconnect(progress,NativeSaveStep.CheckingFiles);
        reply=await Receive(pipe,cancel).ConfigureAwait(false);
        if(reply.Kind=="error")return reply;
        if(reply!=VerifyingImage(sent.Id))
            throw new InvalidDataException("Missing native image verification notice.");
        ReportDisconnect(progress,NativeSaveStep.VerifyingImage);
        reply=await Receive(pipe,cancel).ConfigureAwait(false);
        if(reply.Kind==NativeStep)throw new InvalidDataException("Repeated native save notice.");
        return reply;
    }
}

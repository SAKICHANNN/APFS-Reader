using static Apfs.Reader.DrivePipe;

namespace Apfs.Reader;

public static partial class DriveController
{
    // No drain after merely receiving an old request. Confirm a fresh offer
    // including the worker's current proof and monotonically newer log.
    internal static Message DeviceReleaseOffer(Message command,DriveStatus current)
    {
        if(command is not {Kind:"detach",Text:RequestWorkspaceReceipt,Request:null,Key:null,Offer:null,Selected:null,
            Status:{} requested} ||
            command.Id!=current.SessionId || current.DeviceWorkspace==null ||
            !ValidReceipt(requested,false) || !ValidReceipt(current,false) || !SameDrive(requested,current))
            throw new IOException("未能核实本次设备工作区的卸载请求。");
        return new("device-release-offer",Guid.NewGuid(),Status:current);
    }

    internal static Message AcceptDeviceRelease(DriveStatus requested,Message offer)
    {
        if(offer is not {Kind:"device-release-offer",Request:null,Key:null,Text:null,Offer:null,
            Selected:null,Status:{} current} ||
            offer.Id==Guid.Empty || offer.Id==requested.SessionId || requested.DeviceWorkspace==null ||
            !ValidReceipt(requested,false) || !ValidReceipt(current,false) || !SameDrive(requested,current))
            throw new IOException("后台工作区状态已变化，未确认卸载。");
        return new("device-release-confirm",offer.Id,Status:current);
    }

    // The worker can still refuse the drain. Show a wait state only after
    // sending the complete confirmation. No new frames or deadlines.
    internal static async Task<DriveStatus> SendDeviceConfirmationAsync(Stream pipe,DriveStatus requested,
        Message offer,IProgress<NativeSaveStep>? progress,CancellationToken cancel)
    {
        var confirmation=AcceptDeviceRelease(requested,offer);
        cancel.ThrowIfCancellationRequested();
        await Send(pipe,confirmation,cancel).ConfigureAwait(false);
        ReportDisconnect(progress,NativeSaveStep.WaitingForDeviceEdits);
        return offer.Status!;
    }

    internal static void ConfirmDeviceRelease(Message offer,Message reply,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(offer.Status==null || reply!=AcceptDeviceRelease(offer.Status,offer))
            throw new IOException("未收到与本次工作区匹配的确认，已放弃卸载。");
    }

    internal static DriveStatus ActivationResult(DriveStatus prepared,Message ready)
    {
        if(ready.Kind!="ready" || ready.Id!=prepared.SessionId)
            throw new InvalidDataException("后台挂载确认无效，请刷新盘符列表。");
        if(prepared.DeviceWorkspace==null && ready.Status==null)return prepared;
        if(prepared.DeviceWorkspace==null || ready.Status is not {} active ||
            !ValidReceipt(active,false) || !SameDrive(prepared,active) || active.Errors!=0)
            throw new InvalidDataException("设备工作区未能确认启用后的状态，请刷新盘符列表。");
        return active;
    }
}

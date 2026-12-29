using Apfs.Reader;
using Message=Apfs.Reader.DrivePipe.Message;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void PreviewHandshake(string workspace,DriveStatus editable,string digest,Func<Message,Message> wire)
    {
        var nonce=Guid.NewGuid();
        var ordinary=LocalDrives.Connection(workspace,'R');
        foreach(bool check in new[]{false,true})
        {
            var request=LocalPreviewOpen.Request(workspace,check,'r').Validate(false);
            string? expected=check?digest:null;
            var hello=wire(ImageWorkspaceOpen.Begin(nonce,request,false,expected?.ToLowerInvariant()));
            var parsed=ImageWorkspaceOpen.Parse(hello,nonce,out var opening);
            Require(parsed.PreviewWithCheck==check && parsed.Workspace==null && !parsed.LocalDrive &&
                parsed.Images.Single()==workspace && parsed.Partition==1 && parsed.CheckSpace &&
                parsed.Letter=='R' && opening==expected,"preview mode round trip");
            Reject<ArgumentException>(()=>ImageWorkspaceOpen.Begin(nonce,request,false,check?null:digest),
                "explicit inspection or verified preview required");
            Reject<ArgumentException>(()=>ImageWorkspaceOpen.Begin(nonce,request,true,expected),
                "no preview via interactive volume selection");
            foreach(var changed in new[]{
                hello with{Kind="start",Text=null},hello with{Kind="open-current",Text=null},
                hello with{Kind=ImageWorkspaceOpen.Kind,Text=digest},hello with{Kind="open-local-drive",Text=digest},
                hello with{Kind="open-local-drive-v2",Text=digest},
                hello with{Text=check?null:digest},hello with{Id=Guid.NewGuid()},hello with{Request=ordinary},
                hello with{Request=parsed with{PreviewWithCheck=null}},
                hello with{Request=parsed with{PreviewWithCheck=!check}}})
                Reject<InvalidDataException>(()=>ImageWorkspaceOpen.Parse(wire(changed),nonce,out _),"refuse a mode change");
            foreach(var invalid in new[]{parsed with{Workspace=workspace},parsed with{LocalDrive=true},
                parsed with{CheckSpace=false},parsed with{CreateWorkspace=true},parsed with{AllowPartial=true},
                parsed with{Partition=2},parsed with{Checkpoint=1},parsed with{Snapshot=1},
                parsed with{Volume=Guid.NewGuid()},parsed with{ResourceStreams=true},parsed with{ExpectedIndex=digest},
                parsed with{NativeBaseSha256=digest},parsed with{Images=[workspace,ordinary.Images.Single()]}})
                Reject<ArgumentException>(()=>invalid.Validate(true),"bound preview shape");
            var status=editable with{SourceKind=check?LocalPreviewOpen.Checked:LocalPreviewOpen.Inspect,
                SourceName=Path.GetFileName(workspace),ReadOnly=true,LocalDrive=false,WorkspaceName=null,
                WorkspaceBytes=0,WorkspaceFreeBytes=null,Warning=check?"":LocalPreviewOpen.Unverified};
            var ack=wire(new("prepared",status.SessionId,Status:status,Text:expected));
            Require(ImageWorkspaceOpen.Confirmed(ack,expected,check) && LocalDrives.Ready(parsed,ack.Status!) &&
                !ImageWorkspaceOpen.Confirmed(ack,expected) && !ImageWorkspaceOpen.Confirmed(ack,expected,!check) &&
                !ImageWorkspaceOpen.Confirmed(ack with{Text=check?null:digest},expected,check) &&
                !LocalDrives.Ready(ordinary,status) && !LocalDrives.Ready(parsed,editable) &&
                DriveController.ValidReceipt(status,false) && DriveController.ValidReceipt(status,true) &&
                DriveController.DetachRequest(status).Text==null &&
                DriveController.SameConnection(status,ack.Status!) &&
                !DriveController.SameConnection(status,status with{SourceName="Other.apfswork"}) &&
                !DriveController.SameConnection(status,status with{VolumeName=status.VolumeName+" 2"}) &&
                !DriveController.SameConnection(status,status with{SourceKind="image"}),
                "typed preview confirmation and no workspace receipt on close");
            Require(!LocalDrives.Ready(parsed,status with{SourceName="Other.apfswork"}) &&
                !LocalDrives.Ready(parsed,status with{SourceKind="image"}) &&
                !LocalDrives.Ready(parsed,status with{SourceKind=check?LocalPreviewOpen.Inspect:LocalPreviewOpen.Checked}),
                "pin preview file name and mode");
            foreach(var bad in new[]{status with{WorkspaceBytes=4096},status with{WorkspaceGeneration=1},
                status with{WorkspaceName=status.SourceName},status with{WorkspaceSha256=digest},
                status with{NativeTargetName="result.apfs"},status with{ReadOnly=false},status with{LocalDrive=true},
                status with{VolumeId=Guid.Empty},status with{VolumeXid=2},status with{ResourceStreams=true},
                status with{Capacity=17},status with{RecoveredTailBytes=512},status with{PublishedWorkspace=true}})
                Require(!LocalDrives.Ready(parsed,bad) && !ImageWorkspaceOpen.Confirmed(ack with{Status=bad},expected,check)
                    && !DriveController.ValidReceipt(bad,true),"never acknowledge conflicting preview status");
            if(!check)Require(!LocalDrives.Ready(parsed,status with{Warning=""}),"no missing freshness warning");
        }
        const long step=27;
        var prior=LocalPreviewOpen.Request(workspace,true,'R',step).Validate(false);
        var begin=wire(ImageWorkspaceOpen.Begin(nonce,prior,false,digest));
        var selected=ImageWorkspaceOpen.Parse(begin,nonce,out var full);
        Require(begin.Kind=="local-preview-earlier" && selected.PreviewGeneration==step &&
            selected.PreviewWithCheck==true && full==digest,"exact checked history selection");
        foreach(var bad in new[]{begin with{Kind=LocalPreviewOpen.Checked},begin with{Text=null},
            begin with{Kind="start",Text=null},begin with{Request=prior with{PreviewGeneration=null}},
            begin with{Request=prior with{PreviewWithCheck=false}}})
            Reject<InvalidDataException>(()=>ImageWorkspaceOpen.Parse(wire(bad),nonce,out _),"no implicit step changes");
        foreach(var bad in new[]{prior with{PreviewWithCheck=false},prior with{PreviewWithCheck=null},
            prior with{PreviewGeneration=0},prior with{PreviewGeneration=-1},ordinary with{PreviewGeneration=step}})
            Reject<ArgumentException>(()=>bad.Validate(true),"only checked earlier views accept a positive step");
        var older=editable with{SourceKind=LocalPreviewOpen.Earlier,LocalPreviewGeneration=step,
            SourceName=Path.GetFileName(workspace),ReadOnly=true,LocalDrive=false,WorkspaceName=null,
            WorkspaceBytes=0,WorkspaceFreeBytes=null,Warning=LocalPreviewOpen.EarlierNotice(step)};
        var prepared=wire(new("prepared",older.SessionId,Status:older,Text:digest));
        Require(ImageWorkspaceOpen.Confirmed(prepared,digest,true,step) && LocalDrives.Ready(selected,prepared.Status!) &&
            DriveController.ValidReceipt(older,false) && DriveController.ValidReceipt(older,true) &&
            DriveController.SameConnection(older,prepared.Status!) &&
            !ImageWorkspaceOpen.Confirmed(prepared,digest,true) &&
            !ImageWorkspaceOpen.Confirmed(prepared,digest,true,step+1) &&
            !LocalDrives.Ready(selected with{PreviewGeneration=null},older) &&
            !DriveController.SameConnection(older,older with{LocalPreviewGeneration=step+1}),
            "the checked step survives preparation and inventory");
        foreach(var bad in new[]{older with{Warning=""},older with{LocalPreviewGeneration=null},
            older with{LocalPreviewGeneration=0},older with{LocalPreviewGeneration=-1},
            older with{SourceKind=LocalPreviewOpen.Inspect},older with{SourceKind=LocalPreviewOpen.Checked},
            older with{SourceKind="image"},editable with{LocalPreviewGeneration=step},older with{ReadOnly=false}})
            Require(!DriveController.ValidReceipt(bad,false) && !DriveController.ValidReceipt(bad,true) &&
                !LocalDrives.Ready(selected,bad) && !DriveController.SameConnection(older,bad) &&
                !ImageWorkspaceOpen.Confirmed(prepared with{Status=bad},digest,true,step),
                "reject ambiguous or writable historical views");
        Console.WriteLine("PASS  checked, earlier and inspection-only previews without drive attachment");
    }
}

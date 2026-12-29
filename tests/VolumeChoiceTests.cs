using System.Security.Cryptography;
using Apfs.Reader;
using static Apfs.Reader.DrivePipe;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static async Task VolumeChoiceTests()
    {
        int before=count;
        string fixture=Path.GetFullPath(@"artifacts\sample\MultipleVolumes.apfs");
        using var source=File.OpenRead(fixture);
        Require(source.Length==4194304 && Convert.ToHexString(SHA256.HashData(source))==
            "5610E479B71948444BDF2F7264A574B18952DAE73375DF358B021D0FA03BF2C9","fixture binding");
        var request=new DriveRequest{Images=[fixture],Letter='T'}.Validate(false);
        using var session=Session.Image(fixture);
        var offer=VolumeOffer.Discover(request,session,default);
        Require(offer.Items is [{Name:"拾光档案",Files:11},{Name:"海边相册",Files:1}] && session.Active==null &&
            session.Catalog==null && offer.Ticket!=Guid.Empty,"both current names before directory read");
        var first=offer.Items[0];var selected=offer.Items[1];
        async Task<Message> Wire(Message item)
        {
            using var data=new MemoryStream();
            await Send(data,item,default);
            data.Position=0;
            var copy=await Receive(data,default);
            Require(data.Position==data.Length,"one complete frame");
            return copy;
        }
        static void Reject(Action work)
        {
            try{work();}
            catch(Exception ex) when(ex is InvalidDataException or ArgumentException or NotSupportedException)
            {count++;return;}
            throw new Exception("expected refusal of ambiguous or inappropriate choice");
        }
        var nonce=Guid.NewGuid();
        var frame=await Wire(new("volumes",nonce,Offer:offer));
        Require(frame.Offer is {} rows && rows.Ticket==offer.Ticket && rows.Items.SequenceEqual(offer.Items),
            "volume descriptions delivered without change");
        int invoked=0;
        int index=await frame.Offer!.ChooseAsync(request,(items,_)=>{
            Require(items[1]==selected && items is not ReadOnlyVolume[],"list offered in order");
            invoked++;
            return Task.FromResult<int?>(1);
        },default);
        var answer=await Wire(new("selected",frame.Offer.Ticket,Selected:index));
        Require(invoked==1 && offer.Reply(answer)==1,"second response verified");
        var choice=offer.Bind(request,index);
        Require(choice.Volume==selected.Volume && choice.Checkpoint==null && choice.Partition==1 &&
            choice.ExpectedVolumeXid==20 && choice.ExpectedContainer==selected.Container && choice.AllowPartial==false &&
            choice.Letter=='T' && choice.Images.Single()==fixture,"selection cannot change source or choose historical data");
        var (n,view,header)=choice.SelectVolume(session,default);
        VolumeOffer.CheckCurrent(view);
        Require(ReadOnlyVolume.From(n,view,header)==selected && session.Read(header,null,default).Volume.Name==selected.Name,
            "reinspection of chosen identity and contents");
        var status=new DriveStatus
        {
            SourceKind="image",SourceName=Path.GetFileName(fixture),VolumeName=header.Name,Letter='T',HostPid=90,
            SessionId=Guid.NewGuid(),StartedUtc=DateTimeOffset.UtcNow,VolumeId=header.Uuid,ContainerId=view.Container.Uuid,
            VolumeSerialNumber=81,VolumeXid=header.Xid,Checkpoint=view.Selection.Checkpoint.Xid,Partition=1,
            Capacity=view.Container.Capacity
        };
        Require(selected.Matches(status) && !first.Matches(status),"selected prepared state");
        foreach(var mismatch in new[]{status with{VolumeName=first.Name},status with{VolumeId=first.Volume},
            status with{ReadOnly=false},status with{ResourceStreams=true},status with{NeedsAttention=true},
            status with{Snapshot=7},status with{WorkspaceName="work"},status with{ContainerId=Guid.NewGuid()},
            status with{Checkpoint=21},status with{VolumeXid=19},status with{Partition=2},status with{Capacity=1}})
            Require(!selected.Matches(mismatch),"changed preparation refused");
        foreach(var bad in new[]{request with{Demo=true},request with{Images=[]},request with{Images=[fixture,fixture]},
            request with{Volume=selected.Volume},request with{Partition=2},request with{Checkpoint=20},
            request with{Snapshot=5},request with{CheckSpace=true},request with{ResourceStreams=true},
            request with{AllowPartial=true},request with{Workspace="bad"},request with{CreateWorkspace=true},
            request with{PartitionIndex="bad"},request with{ExpectedIndex="bad"},request with{ExpectedWorkspace="bad"},
            request with{NativeTarget="bad"},request with{NativeBaseSha256="bad"},request with{HistoryBytes=4},
            request with{ExpectedContainer=first.Container},request with{ExpectedVolumeXid=20}})
            Reject(()=>VolumeOffer.CheckRequest(bad));
        foreach(var bad in new[]{answer with{Id=nonce},answer with{Id=Guid.Empty},answer with{Kind="commit"},
            answer with{Key=[]},answer with{Selected=-1},answer with{Selected=2},answer with{Selected=null},
            answer with{Offer=offer},answer with{Text=""},answer with{Request=request},answer with{Status=status}})
            Reject(()=>offer.Reply(bad));
        foreach(var bad in new[]{offer with{Ticket=Guid.Empty},offer with{Items=null!},offer with{Items=[]},
            offer with{Items=[first,null!]},offer with{Items=Enumerable.Repeat(first,VolumeOffer.Limit+1).ToArray()}})
            Reject(()=>bad.Check(request));
        foreach(var row in new[]{selected with{Volume=first.Volume},selected with{Volume=Guid.Empty},
            selected with{Container=Guid.Empty},selected with{Container=Guid.NewGuid()},selected with{Partition=2},
            selected with{Partition=4},selected with{Version=0},selected with{Version=21},selected with{Capacity=4096},
            selected with{Checkpoint=21},selected with{Name=new string('测',100)},selected with{Name=" "},
            selected with{Restriction=(VolumeRestriction)40}})
            Reject(()=>(offer with{Items=[first,row]}).Check(request));
        var another=offer with{Items=[first,selected with{Partition=2,Name=first.Name,Container=Guid.NewGuid()}]};
        another.Check(request);
        Require(another.Bind(request,1).Partition==2 && another.Bind(request,1).Volume==selected.Volume,
            "identical names do not change row identity");
        foreach(var reason in new[]{VolumeRestriction.Unsupported,VolumeRestriction.Encrypted,VolumeRestriction.Sealed})
        {
            var disabled=offer with{Items=[first,selected with{Restriction=reason}]};
            Reject(()=>disabled.Reply(answer));
            Reject(()=>disabled.Bind(request,1));
        }
        try{await offer.ChooseAsync(request,(_,_)=>Task.FromResult<int?>(null),default);throw new Exception("cancellation");}
        catch(ChoiceCancelled error)
        {
            using var pipe=new MemoryStream();
            var startup=new DriveStartup(pipe,_=>Task.FromResult(DriveStartup.ClosedCode(false,null)));
            startup.SendingProof();
            await startup.CheckFailureAsync(error,default);
            Require(!pipe.CanRead,"declined physical pick waits for rollback without timeout wording");
        }
        using var cancel=new CancellationTokenSource();
        try
        {
            await offer.ChooseAsync(request,(_,_)=>{cancel.Cancel();return Task.FromResult<int?>(1);},cancel.Token);
            throw new Exception("late cancellation");
        }
        catch(OperationCanceledException) when(cancel.IsCancellationRequested){count++;}
        Console.WriteLine($"PASS  {count-before} named volume selection checks, pinned current file and explicit choice");
    }
}

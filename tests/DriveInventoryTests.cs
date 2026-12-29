using System.Collections;
using System.Text.Json;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    // All letters are synthetic probe keys. No calls to QueryAsync, the OS or a worker.
    public static void DriveInventoryTests(string output)
    {
        int before=count;
        static DriveStatus Status(char letter)=>new()
        {
            Letter=letter,SessionId=Guid.NewGuid(),HostPid=1000+letter,StartedUtc=DateTimeOffset.UnixEpoch,
            SourceKind="demo",SourceName="demo",VolumeName="synthetic",VolumeSerialNumber=1,
            ContainerId=Guid.NewGuid(),VolumeId=Guid.NewGuid(),VolumeXid=1,Partition=1,Checkpoint=1
        };
        static DriveInventory Inspect(Func<char,CancellationToken,Task<DriveStatus?>> probe,
            CancellationToken token=default)=>DriveController.InspectDrivesCoreAsync(probe,token).GetAwaiter().GetResult();
        static Task<DriveStatus?> Reply(DriveStatus? status)=>Task.FromResult(status);

        using var caller=new CancellationTokenSource();
        const string letters="DEFGHIJKLMNOPQRSTUVWXYZ";
        var pending=letters.ToDictionary(c=>c,_=>new TaskCompletionSource<DriveStatus?>(
            TaskCreationOptions.RunContinuationsAsynchronously));
        var queried=new List<char>();
        var run=DriveController.InspectDrivesCoreAsync((c,token)=>
        {
            queried.Add(c);
            Require(token==caller.Token,"inventory passes caller cancellation to every probe");
            if(c=='K')throw new IOException("private details");
            return pending[c].Task;
        },caller.Token);
        Require(queried.SequenceEqual(letters) && !run.IsCompleted,"inventory starts all D-Z probes once in parallel");
        var first=Status('D');
        var last=Status('Z') with {ReadOnly=false,WorkspaceName="new.apfswork",WorkspaceBytes=4096};
        foreach(char c in letters.Reverse())
        {
            switch(c)
            {
                case 'K':break;
                case 'D':pending[c].SetResult(first);break;
                case 'Z':pending[c].SetResult(last);break;
                case 'T':pending[c].SetException(new TimeoutException());break;
                case 'X':pending[c].SetException(new EndOfStreamException());break;
                case 'W':pending[c].SetException(new IOException("private details"));break;
                case 'J':pending[c].SetException(new InvalidDataException());break;
                case 'G':pending[c].SetException(new JsonException("private details"));break;
                default:pending[c].SetResult(null);break;
            }
        }
        var result=run.GetAwaiter().GetResult();
        Require(result.Count==2 && result[0]==first && result[1]==last &&
            result.SequenceEqual(new[]{first,last}) &&
            ((IEnumerable)result).Cast<object>().SequenceEqual(new object[]{first,last}),
            "inventory verified sessions survive concurrent failures in letter order");
        Require(result.Issues.Select(x=>x.Letter).SequenceEqual("GJKTWX") &&
            result.Issues.All(x=>x.Reason.Contains("无法核实") && !x.Reason.Contains("private")) &&
            result.Issues.Single(x=>x.Letter=='T').Reason.Contains("超时"),
            "inventory exposes each ambiguous letter with a safe reason");
        Reject<NotSupportedException>(()=>((IList<DriveIssue>)result.Issues).Clear(),"inventory issues immutable");

        // Both the wire response and the command must be progress-only.
        // A matching string in a normal IOException cannot identify the state.
        using(var wire=new MemoryStream())
        {
            DrivePipe.Send(wire,new("saving"),default).GetAwaiter().GetResult();
            wire.Position=0;
            var saving=DrivePipe.Receive(wire,default).GetAwaiter().GetResult();
            var busy=Inspect((c,_)=>
            {
                if(c=='U')DriveController.CheckProgress(saving,null);
                if(c=='V')throw new IOException(new Apfs.Mount.WorkspacePublishingException().Message);
                return Reply(c=='D'?first:null);
            });
            Require(busy.SequenceEqual(new[]{first}) && busy.Issues is
                [{Letter:'U',Saving:true},{Letter:'V',Saving:false}] &&
                busy.Issues[0].Reason.Contains("保存") && !busy.Issues[1].Reason.Contains("保存"),
                "only a dedicated query response identifies checkpoint progress");
            Reject<InvalidDataException>(()=>DriveController.CheckProgress(saving,first),
                "progress cannot complete a detach");
            foreach(var malformed in new[]{saving with {Status=first},saving with {Id=Guid.NewGuid()},
                saving with {Key=[]},saving with {Request=new(){Demo=true}},saving with {Text="private details"}})
                Reject<InvalidDataException>(()=>DriveController.CheckProgress(malformed,null),
                    "a progress reply carries no extra fields");
        }
        var empty=Inspect((_,_)=>Reply(null));
        Require(empty.Count==0 && empty.Issues.Count==0,"inventory absent probes produce no status or issue");
        var unavailable=Inspect((_,_)=>throw new IOException());
        Require(unavailable.Count==0 && unavailable.Issues.Select(x=>x.Letter).SequenceEqual(letters),
            "inventory total channel loss does not look like empty success");
        var bad=Inspect((c,_)=>Reply(c switch
        {
            'D'=>first with {Letter='Z'},
            'E'=>Status(c) with {HostPid=0},
            'H'=>Status(c) with {SessionId=Guid.Empty},
            'I'=>Status(c) with {WorkspaceSha256=new string('B',64)},
            'J'=>Status(c) with {NativeXid=2},
            'Z'=>last,
            _=>null
        }));
        Require(bad.SequenceEqual(new[]{last}) && bad.Issues.Select(x=>x.Letter).SequenceEqual("DEHIJ"),
            "inventory never promotes mismatched identities, partial native data or detach-only receipts");

        caller.Cancel();
        int calls=0;
        Reject<OperationCanceledException>(()=>Inspect((_,_)=>{calls++;return Reply(null);},caller.Token),
            "inventory pre-cancel propagates");
        Require(calls==0,"inventory pre-cancel skips every probe");
        foreach(bool failure in new[]{false,true})
        {
            using var cancel=new CancellationTokenSource();
            Reject<OperationCanceledException>(()=>Inspect((c,_)=>
            {
                if(c=='Z')
                {
                    cancel.Cancel();
                    if(failure)throw new IOException();
                }
                return Reply(null);
            },cancel.Token),"inventory cancellation wins even when last probe returns or reports IO failure");
        }
        Reject<OperationCanceledException>(()=>Inspect((_,_)=>Task.FromCanceled<DriveStatus?>(caller.Token)),
            "inventory does not relabel unexpected cancellation as timeout");
        Reject<InvalidOperationException>(()=>Inspect((c,_)=>c=='T'?throw new InvalidOperationException():
            throw new IOException()),"inventory global setup errors propagate alongside local IO failures");
        Reject<UnauthorizedAccessException>(()=>Inspect((_,_)=>Task.FromException<DriveStatus?>(
            new UnauthorizedAccessException())),"inventory permission failures propagate");
        Console.WriteLine($"drive inventory: {count-before} checks, simulated probes only");
    }
}

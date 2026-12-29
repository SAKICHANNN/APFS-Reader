using System.Reflection;
using System.Text.Json;
using Apfs.Device;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Exercise only Options and the post-cleanup receipt decision. No CLI Main,
    // discovery, helper, filesystem access or valid device invocation.
    public static void IndexDeviceCommandTests(Assembly cli)
    {
        int before=count;
        var options=cli.GetType("Apfs.Cli.Options",true)!;
        var program=cli.GetType("Apfs.Cli.Program",true)!;
        var command=program.GetNestedType("IndexDeviceCommand",BindingFlags.NonPublic)!;
        const BindingFlags hidden=BindingFlags.Instance|BindingFlags.NonPublic;
        var current=program.GetField("opt",BindingFlags.Static|BindingFlags.NonPublic)!;
        string device=Guid.NewGuid().ToString("D"),volume=Guid.NewGuid().ToString("D");
        const string path=@"Z:\synthetic\新记录.apfsidx";
        string[] args=["index-device","--device",device,"--volume",volume,"--to",path];
        object Parse(string[] raw)=>Activator.CreateInstance(options,[raw])!;
        void Refuse(string[] raw)
        {
            try{Parse(raw);}
            catch(TargetInvocationException e) when(e.InnerException is ArgumentException){count++;return;}
            throw new Exception("Accepted invalid index-device options: "+string.Join(' ',raw));
        }
        for(int i=1;i<args.Length;i+=2)
        {
            Refuse([..args[..i],..args[(i+2)..]]);
            Refuse([..args,args[i],args[i+1]]);
            Refuse([..args[..(i+1)]]);
        }
        foreach(string id in new[]{Guid.Empty.ToString("D")," "+device,device+" ",device.Replace("-",""),"invalid"})
        {
            Refuse([..args[..2],id,..args[3..]]);
            Refuse([..args[..4],id,..args[5..]]);
        }
        foreach(string bad in new[]{"",new string('0',64),new string('a',63),new string('z',64),new string('A',65)})
            Refuse([..args,"--expected-partition",bad]);
        foreach(string bad in new[]{"relative.apfsidx",@"Z:drive.apfsidx",@"Z:\.apfsidx",@"Z:\CON.apfsidx",
            @"Z:\..\example.apfsidx",@"Z:\components.\example.apfsidx",@"Z:\extra\\example.apfsidx",
            @"\\host\share\example.apfsidx",@"\\?\Z:\example.apfsidx",@"Z:\a.sparsebundle\example.apfsidx",
            @"Z:\index.apfswork",@"Z:\index.apfs",@"Z:\index.apfsindex",path+":alt",path+" ",path+".partial",
            "Z:\\\u202etest.apfsidx",@"Z:\a .apfsidx",@"Z:\"+string.Concat(Enumerable.Repeat("p\\",256))+"test.apfsidx"})
            Refuse([..args[..6],bad]);
        foreach(string other in new[]{"--demo","--image","--drive","--workspace","--segment","--expected","--partition",
            "--allow-partial","--check-space","--snapshot","--checkpoint","--read","--volume","--resource-streams"})
            Refuse([..args,other,"1"]);
        Refuse([..args,"--quiet","--quiet"]);
        Refuse([..args,"--json","--json"]);
        string sha=new('a',64),pin=new('B',64);
        Refuse([..args,"--expected-partition",sha,"--expected-partition",sha]);
        string work=@"Z:\synthetic\工作.apfswork";
        string[] source=["attach","--device",device,"--volume",volume,"--partition-index",path,"--expected-index",pin];
        string[] create=[..source,"--create-workspace",work];
        string[] reopen=[..source,"--workspace",work,"--expected-workspace",sha];
        foreach(string[] good in new[]{create,reopen})
        {
            var mounted=Parse([..good,"--json","--quiet","--drive","T","--check-space"]);
            string? Option(string name)=>(string?)options.GetMethod("Get")!.Invoke(mounted,[name]);
            Require(Option("partition-index")==path && Option("expected-index")==pin &&
                Option(good==create?"create-workspace":"workspace")==work &&
                Option("expected-workspace")==(good==create?null:sha),"manual indexed attach values");
            for(int i=1;i<good.Length;i+=2)
            {
                Refuse([..good[..i],..good[(i+2)..]]);
                Refuse([..good,good[i],good[i+1]]);
            }
            foreach(string field in new[]{"--snapshot","--partition","--checkpoint","--segment","--expected-partition",
                "--native","--image","--expected","--to"})Refuse([..good,field,"1"]);
            foreach(string field in new[]{"--allow-partial","--demo","--resource-streams"})Refuse([..good,field]);
            foreach(string bad in new[]{Guid.Empty.ToString("D"),device+" ",device.Replace("-","")})
            {
                Refuse([..good[..2],bad,..good[3..]]);
                Refuse([..good[..4],bad,..good[5..]]);
            }
            foreach(string bad in new[]{"relative.apfsidx",work,path+":ads",@"\\?\Z:\a.apfsidx",@"Z:\..\a.apfsidx"})
                Refuse([..good[..6],bad,..good[7..]]);
            foreach(string bad in new[]{new string('x',64),new string('0',64),pin[..63],pin+"A"})
                Refuse([..good[..8],bad,..good[9..]]);
        }
        string[] coded=["attach","--device",DevicePartition,"--volume",DeviceVolumeId,"--partition-index",path,
            "--workspace",work,"--device-receipt",DeviceCode];
        var paired=options.GetProperty("DeviceReceipt")!;
        Require(paired.GetValue(Parse([..coded,"--json","--drive","U","--quiet"])) is DeviceWorkspaceReceipt reference &&
            reference.Encode()==DeviceCode && paired.GetValue(Parse(reopen))==null,
            "receipt parsing does not select a drive or alter the manual path");
        for(int i=1;i<coded.Length;i+=2)
        {
            Refuse([..coded[..i],..coded[(i+2)..]]);
            Refuse([..coded,coded[i],coded[i+1]]);
        }
        Refuse([..coded[..2],device,..coded[3..]]);
        Refuse([..coded[..4],volume,..coded[5..]]);
        Refuse([..coded[..7],"--create-workspace",work,..coded[9..]]);
        Refuse([..coded[..^1],DeviceCode+"X"]);
        Refuse([..coded[..^1],DeviceCode[..^1]]);
        Refuse([..coded,"--expected-index",pin]);
        Refuse([..coded,"--expected-workspace",sha]);
        Refuse([..coded,"--snapshot","1"]);
        Refuse([..coded,"--checkpoint","20"]);
        Refuse(["attach","--demo","--workspace",work,"--device-receipt",DeviceCode]);
        Refuse([..args,"--device-receipt",DeviceCode]);
        Refuse([..create,"--expected-workspace",sha]);
        Refuse([..create,"--workspace",work]);
        Refuse([..reopen[..^1],pin.ToLowerInvariant()]);
        Refuse([..reopen[..^1],new string('0',64)]);
        Refuse([..create[..5],"--create-workspace",work]);
        Refuse(["attach","--demo","--expected-index",pin]);
        Refuse(["attach","--demo","--workspace",work,"--expected-workspace",sha]);
        Refuse(["attach","--image",@"Z:\synthetic\x.apfs","--partition-index",path,"--expected-index",pin]);
        Parse(["attach","--device",device,"--volume",volume]);
        Parse(["attach","--demo","--workspace",work]);
        string copy=@"Z:\synthetic\已恢复.apfswork";
        string[] basis=["recover-device",..source[1..],"--workspace",work];
        string[] preview=[..basis,"--preview","--to",copy];
        string[] recover=[..basis,"--to",copy,"--expected-workspace",sha];
        var previewJson=Parse([..preview,"--json","--quiet"]);
        var recoveryPlain=Parse(recover);
        var data=options.GetProperty("Recovery")!;
        var pre=(DeviceRecoveryRequest)data.GetValue(previewJson)!;
        var post=(DeviceRecoveryRequest)data.GetValue(recoveryPlain)!;
        Require(pre==new DeviceRecoveryRequest(Guid.Parse(volume),path,pin,work,copy) &&
            post==pre with{ExpectedWorkspace=sha} &&
            data.GetValue(Parse([..basis,"--preview"])) is DeviceRecoveryRequest {Destination:null},
            "preview without publishing and separately bound recovery");
        Refuse(basis);
        Refuse([..basis,"--to",copy]);
        Refuse([..basis,"--expected-workspace",sha]);
        Refuse([..recover,"--preview"]);
        Refuse([..preview,"--expected-workspace",sha]);
        Refuse([..recover[..^1],pin.ToLowerInvariant()]);
        Refuse([..preview[..^1],work.ToUpperInvariant()]);
        foreach(string bad in new[]{"log.apfswork",path,copy+":ads",copy+" ",@"\\host\s\a.apfswork"})
            Refuse([..preview[..^1],bad]);
        foreach(string[] good in new[]{preview,recover})
        {
            for(int i=1;i<basis.Length;i+=2)
            {
                Refuse([..good[..i],..good[(i+2)..]]);
                Refuse([..good,good[i],good[i+1]]);
            }
            foreach(string bad in new[]{"--demo","--check-space","--allow-partial","--resource-streams"})
                Refuse([..good,bad]);
            foreach(string bad in new[]{"--create-workspace","--image","--partition","--checkpoint","--drive","--segment",
                "--snapshot","--expected","--expected-partition"})Refuse([..good,bad,"1"]);
            Refuse([..good[..2],Guid.Empty.ToString("D"),..good[3..]]);
            Refuse([..good[..4],volume.Replace("-",""),..good[5..]]);
            Refuse([..good[..6],work,..good[7..]]);
            Refuse([..good[..8],new string('0',64),..good[9..]]);
        }
        object plain=Parse(args),json=Parse([..args,"--expected-partition",sha,"--json","--quiet"]);
        Require((string?)options.GetMethod("Get")!.Invoke(json,["to"])==path,"literal index path");
        var result=new PartitionIndexReceipt(4<<20,224,sha,pin,new string('C',64),Guid.NewGuid(),23,Guid.Parse(volume),22);
        var prior=current.GetValue(null);
        var stdout=Console.Out;
        var stderr=Console.Error;
        try
        {
            string Finish(object parsed,Task<HelperExitStatus>? evidence,int code,bool cancel,int expected)
            {
                current.SetValue(null,parsed);
                var instance=Activator.CreateInstance(command,true)!;
                command.GetField("receipt",hidden)!.SetValue(instance,result);
                command.GetField("evidence",hidden)!.SetValue(instance,evidence);
                var output=new StringWriter();
                var errors=new StringWriter();
                Console.SetOut(output);
                Console.SetError(errors);
                int actual=(int)command.GetMethod("Finish",hidden)!.Invoke(instance,[code,new CancellationToken(cancel)])!;
                Require(actual==expected && (actual==0?errors.ToString()=="":output.ToString()=="" && errors.ToString()!=""),
                    "no stdout or success before exit confirmation");
                return output.ToString();
            }
            var confirmed=Task.FromResult(HelperExitStatus.Confirmed);
            Finish(json,null,0,false,3);
            Finish(json,new TaskCompletionSource<HelperExitStatus>().Task,0,false,3);
            Finish(json,Task.FromResult(HelperExitStatus.Unconfirmed),0,false,3);
            Finish(json,Task.FromResult(HelperExitStatus.TimedOut),0,false,3);
            Finish(json,null,0,true,3);
            Finish(json,Task.FromResult(HelperExitStatus.TimedOut),0,true,3);
            using var afterPublish=JsonDocument.Parse(Finish(json,confirmed,0,true,0));
            Require(afterPublish.RootElement.GetProperty("note").GetString()!.Contains("取消时索引已保存") &&
                afterPublish.RootElement.GetProperty("result").GetProperty("indexSha256").GetString()==pin,
                "only verified publication survives a late cancel");
            foreach(int code in new[]{1,3,130})Finish(json,confirmed,code,false,code);
            using var document=JsonDocument.Parse(Finish(json,confirmed,0,false,0));
            var root=document.RootElement;
            Require(root.GetProperty("type").GetString()=="index-device" && root.GetProperty("path").GetString()==path &&
                root.GetProperty("device").GetGuid()==Guid.Parse(device) &&
                root.GetProperty("result").GetProperty("partitionSha256").GetString()==sha &&
                root.GetProperty("result").GetProperty("indexSha256").GetString()==pin,"single complete JSON receipt");
            var simulated=new WorkspaceRecoveryResult(new string('C',64),2,24576,20480,4096,sha,new string('D',64),
                1,14,DeviceRecovery.Warning(2,4096));
            string Print(object opts,DeviceRecoveryRequest chosen,bool isPreview)
            {
                current.SetValue(null,opts);
                var output=new StringWriter();
                Console.SetOut(output);
                program.GetMethod("EmitRecovery",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,
                    [Guid.Parse(device),chosen,simulated,isPreview]);
                return output.ToString();
            }
            using var record=JsonDocument.Parse(Print(previewJson,pre,true));
            var saved=record.RootElement;
            Require(saved.GetProperty("type").GetString()=="recover-device" &&
                !saved.GetProperty("published").GetBoolean() && saved.GetProperty("preview").GetBoolean() &&
                saved.GetProperty("result").GetProperty("sourceSha256").GetString()==sha &&
                saved.GetProperty("result").GetProperty("recoveredTailBytes").GetInt64()==4096,
                "preview JSON distinguishes hashes and publication");
            string review=Print(recoveryPlain,post,false);
            Require(review.Contains("已另存") && review.Contains(copy) && review.Contains("无法证明") &&
                review.Contains(sha) && review.Contains(simulated.TargetSha256),"recovery text includes rollback warning");
            string human=Finish(plain,confirmed,0,false,0);
            Require(human.Contains(sha) && human.Contains(pin) && human.Contains("另行保管") &&
                human.Contains("不能代替备份") && !human.Contains('�'),"readable receipt and limitations");
        }
        finally{Console.SetOut(stdout);Console.SetError(stderr);current.SetValue(null,prior);}
        Console.WriteLine($"PASS  {count-before} index-device, indexed attach, recover-device and synthetic receipt checks");
    }
}

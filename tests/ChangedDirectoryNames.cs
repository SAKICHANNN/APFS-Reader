using Apfs.Mount;
using System.Text;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void ChangedDirectoryNames()
    {
        const ulong first=WorkspaceTree.FirstNew;
        ulong t=WorkspaceTree.Now;
        WorkspaceName alpha=new(first,1,"Alpha",false,false);
        var beta=alpha with{Key=first+1,Name="Beta"};
        WorkspaceContent file=new(first,WorkspaceTree.Archive,t,t,t,t,WorkspaceData.Original(0));
        var second=file with{Key=first+1};
        var root=file with{Key=1,Attributes=WorkspaceTree.Directory,Data=null};
        var ordered=new WorkspaceManifest(first+2,[alpha,beta],[root,file,second]);
        var swapped=ordered with{Names=[beta,alpha],Contents=[file,second,root]};
        var reversed=ordered with{Contents=[second,file,root]};
        var encoded=ordered.Encode();
        Require(swapped.Encode().AsSpan().SequenceEqual(encoded) && reversed.Encode().AsSpan().SequenceEqual(encoded) &&
            swapped.Names[0]==beta && swapped.Contents[2]==root && reversed.Contents[0]==second,
            "unsorted input, root last and unchanged caller arrays");
        Reject<InvalidDataException>(()=>(ordered with{Names=[alpha,alpha]}).Encode(),"duplicate key after ordering");
        Reject<InvalidDataException>(()=>(ordered with{Contents=[file,null!,root]}).Encode(),"missing before root");
        var policy=new BlankVolumeAdmission(16,standalone:true);
        long expected=14*4096;
        foreach(string text in new[]{"", "NUL.txt","x/alpha","tail ","\u2066file","a\ud800","x\n","missing."})
        {
            var changed=alpha with{Name=text};
            Require(!changed.Valid && !changed.Portable,"invalid replacement");
            var invalid=ordered with{Names=[changed,beta]};
            Reject<InvalidDataException>(()=>invalid.Encode(),"changed spelling invalidates manifest");
            Reject<WorkspaceRefused>(()=>policy.Check(invalid),"changed spelling invalidates admission");
            Require(policy.Check(ordered)==expected,"no state retained after a refused entry");
        }
        foreach(string text in new[]{"Cafe\u0301","a\ufdd0","x\U0001fffe",new string('a',241)})
        {
            var changed=alpha with{Name=text};
            Require(changed.Valid && !changed.Portable,"export restrictions independent of manifest");
            var invalid=ordered with{Names=[changed,beta]};
            Require(WorkspaceManifest.Decode(invalid.Encode()).Names[0]==changed,"valid local spelling survives");
            Reject<WorkspaceRefused>(()=>policy.Check(invalid),"invalid export spelling denied");
        }
        var fixedVolume=new BlankVolumeAdmission(16);
        foreach(string text in new[]{new string('a',121),new string('画',240),new string('a',238)+"🌍"})
        {
            var longName=alpha with{Name=text};
            var valid=ordered with{Names=[longName,beta]};
            Require(longName.Portable && policy.Check(valid)==expected &&
                WorkspaceManifest.Decode(valid.Encode()).Names[0]==longName,"standalone long name survives replay");
            Reject<WorkspaceRefused>(()=>fixedVolume.Check(valid),"fixed catalog keeps 120-unit limit");
        }
        var restored=(alpha with{Name="NUL"}) with{Name="夏天🌍.jpg"};
        var moved=ordered with{Names=[restored,beta]};
        Require(restored.Valid && restored.Portable && restored.Utf8Length==Encoding.UTF8.GetByteCount(restored.Name) &&
            WorkspaceManifest.Decode(moved.Encode()).Names[0]==restored && policy.Check(moved)==expected,
            "replacement recomputes UTF-8 length and eligibility");
        var duplicate=ordered with{Names=[alpha,beta with{Name="ALPHA"}]};
        var absent=ordered with{Names=[alpha,beta with{Parent=first+9}]};
        var shared=ordered with{Contents=[root,file,file]};
        foreach(var invalid in new[]{duplicate,absent,shared})
        {
            Reject<WorkspaceRefused>(()=>policy.Check(invalid),"revalidate siblings, parents and content IDs");
            Require(policy.Check(ordered)==expected,"fresh validation after refusal");
        }
        Parallel.For(0,128,new ParallelOptions{MaxDegreeOfParallelism=4},i=>
        {
            if((i&1)==0)
            {
                try{policy.Check(duplicate);}
                catch(WorkspaceRefused){return;}
                throw new Exception("Concurrent duplicate admitted");
            }
            if(policy.Check(moved)!=expected)throw new Exception("Concurrent table contamination");
        });
        Require(policy.Check(ordered)==expected,"concurrent scratch lending");
    }
}

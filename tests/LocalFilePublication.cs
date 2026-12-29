using System.IO.Pipes;
using Apfs.Mount;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void LocalFilePublication()
    {
        foreach(string edit in new[]{"write","properties","overwrite"})
        foreach(int failure in new[]{1,2})
        {
            using var image=Fresh(4,[],static (_,_,_)=>throw new InvalidOperationException());
            var catalog=InspectFresh(image);
            using var pipe=new AnonymousPipeServerStream(PipeDirection.Out);
            ContinuationFile Memory()=>new(new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(),ownsHandle:false));
            string id=new('A',64);
            var memory=Memory();
            using var log=new WorkspaceLog(memory,id,true);
            log.StartFingerprint();
            WorkspaceTree Attach(WorkspaceLog journal)
            {
                var drive=new WorkspaceTree(catalog,journal,()=>1L<<30);
                drive.Bind(new BlankVolumeAdmission(60,standalone:true));
                return drive;
            }
            var tree=Attach(log);
            var file=tree.Create(@"\draft",false,0);
            tree.Write(file,0,[1,2,3,4]);
            tree.Resize(file,2);
            tree.Create(@"\Album",true,0);
            tree.Rename(file,@"\Album\image.bin",false);
            var second=tree.Create(@"\second.bin",false,0);
            tree.Write(second,0,[11,12]);
            tree.Write(file,2,[3,4]);
            tree.Delete(second);
            var old=file.Info;
            long generation=log.Generation;
            var space=tree.AdmissionSpace;
            ulong stamp=old.Write+1000;
            long before=log.FileBytes;
            Reject<WorkspaceRefused>(()=>tree.Basic(file,uint.MaxValue,0,0,1,0),
                "reject unsupported APFS time before changing the row");
            Require(log.FileBytes==before && !tree.Failed && tree.AdmissionSpace==space &&
                ReferenceEquals(file.Info,old) && log.Generation==generation,"unsupported time is retryable");
            void Change()
            {
                if(edit=="properties")tree.Basic(file,WorkspaceTree.Hidden,0,0,stamp,0);
                else if(edit=="overwrite")tree.Overwrite(file,WorkspaceTree.Hidden,true);
                else tree.Write(file,0,[8,9]);
            }
            int flushes=0;
            memory.Barrier=()=>
            {
                if(++flushes==failure)throw new IOException("Simulated local commit failure.");
            };
            Reject<IOException>(Change,edit+" no acknowledgement on barrier "+failure);
            Require(tree.Failed && log.Faulted && log.Generation==generation && flushes==failure &&
                ReferenceEquals(file.Info,old) && tree.AdmissionSpace==space && tree.LocalItems==2,
                "no tentative rows leak through a failed barrier");
            Reject<WorkspaceRefused>(()=>tree.Resize(file,0),"no subsequent edits after uncertain flush");
            // The simulated stream keeps all written bytes, including a
            // complete seal whose second barrier failed. A new open must
            // select that seal if present, never a mixture of the two rows.
            byte[] bytes=new byte[checked((int)memory.Length)];
            memory.Position=0;
            memory.ReadExactly(bytes.AsSpan());
            var fresh=Memory();
            fresh.Write(bytes);
            using var recovered=new WorkspaceLog(fresh,id,false);
            var saved=new WorkspaceTree(catalog,recovered,()=>1L<<30);
            var data=new byte[4];
            byte[] expected=failure==1 || edit=="properties"?[1,2,3,4]:edit=="overwrite"?[]:[8,9,3,4];
            var item=saved.Find(@"\Album\image.bin")!;
            bool hidden=failure==2 && edit!="write";
            Require(recovered.Generation==generation+failure-1 && (recovered.RecoveredTailBytes>0)==(failure==1) &&
                item.Length==expected.Length && saved.Read(item,0,data)==expected.Length &&
                data.AsSpan(0,expected.Length).SequenceEqual(expected) &&
                ((item.Info.Attributes&WorkspaceTree.Hidden)!=0)==hidden &&
                (edit!="properties" || item.Info.Write==(failure==2?stamp:old.Write)) &&
                saved.Find(@"\second.bin")==null,edit+" reopens an entire committed row");
            if(failure==1)
                Reject<InvalidOperationException>(()=>saved.Bind(new BlankVolumeAdmission(60,standalone:true)),
                    "no local drive with an interrupted tail");
            else
            {
                saved.Bind(new BlankVolumeAdmission(60,standalone:true));
                Require(saved.AdmissionSpace!.Value.RemainingBytes==space!.Value.RemainingBytes+
                    (edit=="overwrite"?4096:0),"only overwrite gives back a data page");
                saved.Write(item,1,[6,7]);
                recovered.VerifyCommitted();
                Require(saved.Generation==generation+2 && saved.LocalItems==2,"edit after complete replay");
            }
        }
    }
}

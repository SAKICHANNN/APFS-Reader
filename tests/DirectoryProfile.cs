using System.Diagnostics;
using System.IO.Pipes;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Timing is diagnostic only. Content, generation and replay must match
    // regardless of machine speed, JIT activity or other work on the PC.
    public static void DirectoryProfile(bool sustained=false)
    {
        MountRuntime.Prepare();
        using var image=Fresh(4,[],static (_,_,_)=>throw new InvalidOperationException());
        var catalog=InspectFresh(image);
        using var pipe=new AnonymousPipeServerStream(PipeDirection.Out);
        using var handle=new SafeFileHandle(pipe.SafePipeHandle.DangerousGetHandle(),ownsHandle:false);
        using var log=new WorkspaceLog(new ContinuationFile(handle),new string('7',64),true);
        log.StartFingerprint();
        int rounds=sustained?96:12,n=LocalDrives.MaxEntries-rounds;
        const ulong first=WorkspaceTree.FirstNew;
        ulong t=WorkspaceTree.Now;
        var names=Enumerable.Range(0,n).Select(i=>new WorkspaceName(first+(ulong)i,1,
            i%2==0?$"frame-{i:D6}.jpg":$"旅行相册-{i:D6}.heic",false,false)).ToArray();
        var files=names.Select(f=>new WorkspaceContent(f.Key,WorkspaceTree.Archive,t,t,t,t,WorkspaceData.Original(0))).ToArray();
        var snapshot=new WorkspaceManifest(first+(ulong)n,names,files);
        var initial=snapshot.Encode();
        log.Commit(initial);
        var tree=new WorkspaceTree(catalog,log,()=>32L<<30);
        var policy=new BlankVolumeAdmission((int)(LocalDrives.CapacityBytes/4096),standalone:true);
        tree.Bind(policy);
        var buffer=new byte[initial.Length];

        void Measure(string label,Action<int> action)
        {
            var samples=new List<double>(rounds);
            long bytes=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<rounds;i++)
            {
                long start=Stopwatch.GetTimestamp();
                action(i);
                samples.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            long allocated=GC.GetAllocatedBytesForCurrentThread()-bytes;
            samples.Sort();
            Console.WriteLine(FormattableString.Invariant(
                $"PROFILE  {label} median {samples[rounds/2]:F2} ms, mean {samples.Average():F2} ms, {allocated/rounds} B/op"));
        }

        Measure("admission",_=>policy.Check(snapshot));
        Measure("encode",_=>snapshot.EncodeForCommit(buffer,initial.Length));
        Require(initial.AsSpan().SequenceEqual(buffer),"profile encoder output");
        // Isolate a metadata change in the last file of a full directory.
        // The manifest trailer changes too. Its prefix should be one copy.
        var touched=(WorkspaceContent[])files.Clone();
        touched[^1]=touched[^1] with{Write=t+1,Change=t+1};
        byte[] revision=(snapshot with{Contents=touched}).Encode();
        byte[]? patch=null;
        Measure("patch",_=>
        {
            patch=WorkspaceDelta.EncodeLocal(initial,revision,4096,out bool extended);
            Require(!extended && patch!=null,"last file needs just an ordinary delta");
        });
        Require(WorkspaceDelta.Decode(initial,patch!,revision.Length).AsSpan().SequenceEqual(revision),
            "last file delta readback");
        long start=log.FileBytes;
        Measure("create",i=>tree.Create($"\\extra-{i}.bin",false,0));
        var file=tree.Find(@"\extra-0.bin")!;
        var data=new byte[WorkspaceData.Page];
        Measure("write",i=>
        {
            data[0]=(byte)i;
            tree.Write(file,0,data);
        });
        ulong stamp=WorkspaceTree.Now;
        Measure("file-time",i=>tree.Basic(file,uint.MaxValue,0,0,stamp+(ulong)i+1,0));
        Measure("rename",i=>tree.Rename(file,$"\\new-{i}.bin",false));
        log.VerifyCommitted();
        var reopened=new WorkspaceTree(catalog,log,()=>32L<<30);
        reopened.Bind(policy);
        var saved=reopened.Find($"\\new-{rounds-1}.bin")!;
        var bytes=new byte[data.Length];
        Require(reopened.Generation==1+4*rounds && reopened.LocalItems==n+rounds && saved.Info.Write==stamp+(ulong)rounds &&
            reopened.Read(saved,0,bytes)==data.Length && data.AsSpan().SequenceEqual(bytes),
            "directory benchmark must replay every edit");
        Console.WriteLine($"PASS  {rounds} creates, overwrites, time updates and renames, {reopened.LocalItems} entries, {log.FileBytes-start} bytes added");
    }
}

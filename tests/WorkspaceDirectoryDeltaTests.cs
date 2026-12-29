using System.Buffers.Binary;
using System.Security.Cryptography;
using Apfs.Mount;
using Apfs.Reader;
using Microsoft.Win32.SafeHandles;

namespace Apfs.Tests;

internal static partial class Suite
{
    static void DirectoryLogChecks(string dir,SafeFileHandle pipe,ContinuationFile stream,WorkspaceLog log,
        string identity,List<long> ends)
    {
        const int page=4096;
        var bytes=new byte[checked((int)log.FileBytes)];
        stream.Position=0;
        stream.ReadExactly(bytes.AsSpan());
        string Hash(long n)=>Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0,(int)n)));
        var path=Path.Combine(dir,"directory.bin");
        using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))output.Write(bytes);
        using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None))
        using(var current=new WorkspaceLog(input,identity,false))
        {
            Require(current.Generation==5 && current.Metadata!.AsSpan().SequenceEqual(log.Metadata) &&
                current.RecoveredTailBytes==0 && Hash(bytes.Length)==log.Fingerprint,"cold directory replay");
            for(int i=1;i<ends.Count;i++)
            {
                long size=ends[i]-ends[i-1];
                Require(size==(i==3?3:2)*page && bytes.AsSpan((int)ends[i]-8,8).SequenceEqual("COMMIT03"u8),
                    "one directory delta page and seal for edit "+i);
                using var earlier=current.Earlier(i);
                var scan=WorkspaceRecovery.Scan(input,current,current.FileBytes,default,null,earlier);
                Require(scan.Original==log.Fingerprint && scan.Prefix==Hash(ends[i-1]) &&
                    earlier.FileBytes==ends[i-1] && earlier.Generation==i,"authenticated prefix "+i);
                var selected=WorkspaceManifest.Decode(earlier.Metadata!);
                var copy=selected.Contents.FirstOrDefault(c=>c.Key==WorkspaceTree.FirstNew+LocalDrives.MaxEntries);
                Require(selected.Names.Length==LocalDrives.MaxEntries-(i==2?1:0) &&
                    (i<=2?copy==null:copy?.Data?.Length==(i==3?0:7)),"earlier directory contents "+i);
            }
        }
        WorkspaceLog Open(ReadOnlySpan<byte> data)
        {
            // Each test stream owns its wrapper, never the anonymous pipe.
            var memory=new ContinuationFile(new SafeFileHandle(pipe.DangerousGetHandle(),ownsHandle:false));
            memory.Write(data);
            return new WorkspaceLog(memory,identity,false);
        }
        // A partial seal is an uncommitted tail. An invalid complete seal
        // must fail, even when an older revision would be readable.
        using(var missed=Open(bytes.AsSpan(0,bytes.Length-1)))
            Require(missed.Generation==4 && missed.RecoveredTailBytes==bytes.Length-1-ends[3],
                "interrupted directory seal");
        var damaged=bytes.ToArray();
        damaged[^1]^=1;
        Reject<InvalidDataException>(()=>Open(damaged),"complete damaged directory seal");
        bytes.CopyTo(damaged,0);
        var seal=damaged.AsSpan(damaged.Length-page);
        "COMMIT02"u8.CopyTo(seal);
        "COMMIT02"u8.CopyTo(seal[^8..]);
        SHA256.HashData(seal[..^40],seal[^40..^8]);
        Reject<InvalidDataException>(()=>Open(damaged),"legacy seal cannot authorize aligned copy");
        bytes.CopyTo(damaged,0);
        seal[144]=1;
        SHA256.HashData(seal[..^40],seal[^40..^8]);
        Reject<InvalidDataException>(()=>Open(damaged),"reserved directory seal field");
        Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes),"directory history unchanged");
        DirectoryCopyBounds();
        DirectoryDeltaRoundTrips();
    }

    static void DirectoryDeltaRoundTrips()
    {
        const ulong first=WorkspaceTree.FirstNew;
        var random=new Random(67059);
        const int n=2048;
        var names=Enumerable.Range(0,n).Select(i=>new WorkspaceName(first+(ulong)i,1,
            "item-"+i+new string('名',i%23),i%11==0,false)).ToArray();
        byte[] Encode(WorkspaceName[] list)
        {
            var data=list.Select(v=>new WorkspaceContent(v.Key,v.Folder?16u:32u,1,2,3,4,
                v.Folder?null:WorkspaceData.Original(0))).ToArray();
            return new WorkspaceManifest(first+n+1,list,data).Encode();
        }
        var basis=Encode(names);
        int upgraded=0;
        for(int i=0;i<32;i++)
        {
            int drop=random.Next(n);
            var changed=names.ToArray();
            for(int j=0;j<=i%7;j++)
            {
                int k=random.Next(n);
                changed[k]=changed[k] with{Name="renamed-"+k+new string('Z',random.Next(36))};
            }
            changed[drop]=new(first+n,1,"added-"+i,i%3==1,false);
            byte[] target=Encode(changed);
            var source=i%2==0?basis:target;
            var end=i%2==0?target:basis;
            var classic=WorkspaceDelta.Encode(source,end,end.Length);
            var patch=WorkspaceDelta.EncodeLocal(source,end,end.Length,out bool directory);
            Require(patch!=null && WorkspaceDelta.Decode(source,patch,end.Length,directory).AsSpan().SequenceEqual(end),
                "mixed file and folder changes "+i);
            Require(directory?classic==null || classic.Length>=patch!.Length+4096:
                patch.AsSpan().SequenceEqual(classic),"only upgrade with a full page saving "+i);
            if(directory)upgraded++;
        }
        Require(upgraded>=24,"both directions exercise directory records");
    }

    static void DirectoryCopyBounds()
    {
        var input=new byte[1024];
        new Random(674).NextBytes(input);
        byte[] Copy(int at,int units=1)
        {
            byte[] patch=[3,0,0,0,0,0,0];
            BinaryPrimitives.WriteUInt16LittleEndian(patch.AsSpan(1),checked((ushort)(units-1)));
            BinaryPrimitives.WriteInt32LittleEndian(patch.AsSpan(3),at);
            return patch;
        }
        void Invalid(byte[] patch,int n=256)=>Reject<InvalidDataException>(
            ()=>WorkspaceDelta.Decode(input,patch,n,true),"invalid directory copy");
        Invalid([3,0,0,4,0,0]);
        Invalid([1,0,0]);
        Invalid(Copy(-1));
        Invalid(Copy(0));
        Invalid(Copy(768));
        Invalid(Copy(769));
        Invalid(Copy(int.MaxValue));
        Invalid(Copy(333,2));
        Invalid([..Copy(45),..Copy(301)],512);
        Invalid([..Copy(32),0]);
        Reject<InvalidDataException>(()=>WorkspaceDelta.Decode(input,Copy(15),256),"legacy invalid opcode");
        var output=WorkspaceDelta.Decode(input,[..Copy(73),..Copy(31)],259,true);
        Require(output.AsSpan(0,256).SequenceEqual(input.AsSpan(73,256)) &&
            output.AsSpan(256).SequenceEqual(input.AsSpan(31,3)),"adjacent runs with different positions");
        var ordinary=WorkspaceDelta.EncodeLocal(input,input,3,out bool extension);
        Require(!extension && ordinary is [1,3,0],"no new encoding when the ordinary patch fits");
    }
}

using Apfs.Core;
using Apfs.Mount;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static Fsp.FileSystemBase;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class LimitCases
    {
        static void CrossLegacyLimit(string dir,Catalog source)
        {
            const int old=65_536;
            const long boundary=4L<<30;
            Require(old==WorkspaceData.LegacyBlocks && boundary==(long)old*Page,"original page budget");
            using var file=new MemoryLog(Path.Combine(dir,"large"));
            using var log=new WorkspaceLog(file,Pin,true);
            var tree=new WorkspaceTree(source,log,()=>Free);
            var info=tree.Find(@"\empty")!.Info;

            // Materialize every page with a distinct one-byte log record.
            // The rest of each 64 KiB page reads as zeros. This needs no
            // multi-gigabyte file, mapping or large process buffer.
            var pages=new SortedDictionary<long,WorkspaceChunk>();
            for(int i=0;i<old;i++)pages.Add(i,log.Append([5]));
            var data=new WorkspaceData(boundary,0,pages);
            var v1=new WorkspaceManifest(First,[],[info with{Data=data}]).Encode();
            Require(v1.AsSpan().StartsWith("APFSMAN1"u8),"the existing 4 GiB table stays v1");
            RejectWrongVersion(v1,'2');
            log.Commit(v1);

            tree=new WorkspaceTree(source,log,()=>Free);
            var item=tree.Find(@"\empty")!;
            var fs=new WorkspaceFileSystem(tree,72,new MountCounters(),message=>throw new Exception(message));
            Require(fs.Open(item.Path,0,3,out var node,out var desc,out _,out _)==0,"open v1 data in the driver");
            byte[] input=[9,10,11,12,13];
            var pin=GCHandle.Alloc(input,GCHandleType.Pinned);
            try
            {
                Require(fs.Write(node,desc,pin.AddrOfPinnedObject(),boundary-2,(uint)input.Length,false,false,
                    out uint written,out var result)==STATUS_SUCCESS && written==input.Length &&
                    result.FileSize==boundary+3 && item.Info.Data!.BlockCount==old+1,"cross 4 GiB in one callback");
                Require(fs.Flush(node,desc,out _)==0 && !tree.Failed,"flush extended page table");
            }
            finally
            {
                pin.Free();
                fs.Cleanup(node,desc,item.Path,0);
                fs.Close(node,desc);
            }
            var v2=log.Metadata!;
            Require(v2.AsSpan().StartsWith("APFSMAN2"u8) && v2.Length==v1.Length+52 &&
                WorkspaceManifest.HasSignature(v2) && WorkspaceManifest.HasSignature(v1) &&
                WorkspaceManifest.HasSignature("APFSMAN3"u8) &&
                !WorkspaceManifest.HasSignature("APFSMAN4"u8) && !WorkspaceManifest.HasSignature("APFSMAN"u8),
                "canonical large table and recovery snapshot markers");
            RejectWrongVersion(v2,'1');
            RejectWrongVersion(v2,'3');
            RejectWrongVersion(v2,'4');
            var extended=WorkspaceManifest.Decode(v2);
            Require(extended.Encode().AsSpan().SequenceEqual(v2),"stable v2 encoding");
            log.VerifyCommitted();
            tree=new WorkspaceTree(source,log,()=>Free);
            item=tree.Find(item.Path)!;
            byte[] check=new byte[10];
            Require(tree.Read(item,boundary-4,check)==7 && check.SequenceEqual(new byte[]{0,0,9,10,11,12,13,0,0,0}),
                "crossing data and EOF after reopen");
            Require(tree.Read(item,0,check)==10 && check[0]==5 && check.AsSpan(1).IndexOfAnyExcept((byte)0)<0,
                "high offsets did not wrap");
            tree.Write(item,boundary+2,[14]);
            log.VerifyCommitted();
            Require(tree.Replay(source).Find(item.Path)?.Length==boundary+3 &&
                tree.Read(item,boundary+2,check)==1 && check[0]==14,"extended replacement and delta replay");
            tree.Resize(item,boundary);
            log.VerifyCommitted();
            var reduced=tree.Replay(source);
            var final=reduced.Find(item.Path)!;
            Require(log.Metadata!.AsSpan().StartsWith("APFSMAN1"u8) && final.Info.Data!.BlockCount==old &&
                reduced.Read(final,boundary-2,check)==2 && check[0]==9 && check[1]==10 &&
                reduced.Read(final,boundary,check)==0,"truncation returns to the v1 page table");
            Console.WriteLine("PASS  sparse 4 GiB crossing, v1 and v2 boundaries, driver callback, seal verification and replay");
        }

        static void RejectWrongVersion(byte[] source,char version)
        {
            byte[] copy=(byte[])source.Clone();
            copy[7]=(byte)version;
            SHA256.HashData(copy.AsSpan(0,copy.Length-32),copy.AsSpan(^32));
            Reject<InvalidDataException>(()=>WorkspaceManifest.Decode(copy),"noncanonical manifest version");
        }
    }
}

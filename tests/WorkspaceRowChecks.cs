using Apfs.Core;
using Apfs.Mount;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class LimitCases
    {
        // Use the independent, uncached encoder after every commit. Cover
        // the first warm table, group boundaries, partial rewrites, sparse
        // gaps, branches from a retained version and multiple checkpoints.
        static void RowChecks(string dir,Catalog source)
        {
            using var file=new MemoryLog(Path.Combine(dir,"rows"));
            using var log=new WorkspaceLog(file,Pin,true);
            var tree=new WorkspaceTree(source,log,()=>Free);
            var info=tree.Find(@"\empty")!.Info;
            var map=new SortedDictionary<long,WorkspaceChunk>();
            for(int i=0;i<1025;i++)map.Add(i,log.Append([5]));
            var initial=new WorkspaceData(1025L*Page,0,map);
            byte[] Snapshot(WorkspaceContent value)=>new WorkspaceManifest(First,[],[value]).Encode();
            log.Commit(Snapshot(info with{Data=initial}));
            tree=new WorkspaceTree(source,log,()=>Free);
            var item=tree.Find(@"\empty")!;
            void Match()
            {
                var actual=log.Metadata!;
                Require(actual.AsSpan().SequenceEqual(Snapshot(item.Info)),"same bytes as canonical workspace encoder");
                actual[0]=0;
                Require(log.Metadata![0]=='A',"callers never hold a writable journal image");
            }
            tree.Write(item,0,[1]);
            Match();
            var retained=item.Info;
            byte[] original=Snapshot(retained);
            var rng=new Random(7411);
            for(int i=0;i<145;i++)
            {
                int block=i<8 ? new[]{0,255,256,257,511,512,1023,1024}[i]:rng.Next(1025);
                int within=i%5==0?Page-1:rng.Next(Page);
                long at=(long)block*Page+within;
                byte[] value=[(byte)i,42,(byte)(i+1)];
                long prior=tree.Generation;
                tree.Write(item,at,value);
                Require(tree.Generation==prior+1,"exactly one rewrite");
                Match();
                if(i%19==0)log.VerifyCommitted();
            }
            tree.WriteBuffer(item,250L*Page+35,3*1024*1024+71,(_,buffer,count)=>buffer.AsSpan(0,count).Fill(91));
            Match();
            tree.Write(item,item.Length+2*Page,[9]);
            Match();
            tree.Resize(item,512L*Page-1);
            Match();
            tree.Resize(item,600L*Page);
            Match();
            tree.Write(item,512L*Page,[2]);
            Match();
            tree.Resize(item,1);
            Match();
            log.VerifyCommitted();

            var keep=new WorkspaceManifest(First,[],[retained]);
            byte[] padded=new byte[original.Length+53];
            Array.Fill(padded,(byte)0xA5);
            keep.EncodeForCommit(padded,original.Length);
            Require(padded.AsSpan(0,original.Length).SequenceEqual(original) &&
                padded.AsSpan(original.Length).IndexOfAnyExcept((byte)0xA5)<0,"immutable rows and exact buffer span");
            Reject<InvalidDataException>(()=>keep.EncodeForCommit(padded,original.Length+1),"unexpected revision size");
            var duplicate=retained with{Key=retained.Key+1};
            var overlap=new WorkspaceManifest(First,[],[retained,duplicate]);
            int twice=WorkspaceManifest.Envelope+2*WorkspaceManifest.SizeOf(retained);
            Reject<InvalidDataException>(()=>overlap.EncodeForCommit(new byte[twice],twice),
                "cached rows cannot bypass cross-file overlap checks");

            var pending=new WorkspaceLog.Pending(log,keep,original.Length);
            tree.Write(item,0,[32]);
            Match();
            Reject<InvalidOperationException>(()=>pending.Publish(source),"superseded publication");
            Match();
            var current=new WorkspaceManifest(First,[],[item.Info]);
            var once=new WorkspaceLog.Pending(log,current,log.MetadataSize);
            once.Publish(source);
            long committed=log.Generation;
            Reject<InvalidOperationException>(()=>once.Publish(source),"duplicate publication");
            Require(log.Generation==committed && !log.Faulted,"no second seal or fault");
            log.VerifyCommitted();
            Console.WriteLine("PASS  cached and full encodings match across 145 rewrites, resize, sparse writes and replay");
        }
    }
}

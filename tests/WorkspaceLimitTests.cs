using Apfs.Mount;
using Apfs.Reader;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using static Fsp.FileSystemBase;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceLimitTests(string root)
    {
        MountRuntime.Prepare();
        LimitCases.Run(root);
    }

    static partial class LimitCases
    {
        const string Pin="8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2";
        const int Page=65536,Limit=16*1024*1024;
        const ulong First=1UL<<63;
        const long Free=1L<<30;

        // The production log receives a seekable FileStream. All I/O here
        // stays in memory. Repeating block pages share a template, but
        // every address and all other bytes are checked before sharing.
        sealed class MemoryLog(string path):FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1)
        {
            readonly List<byte[]> pages=[];
            readonly byte[]?[] templates=new byte[17][];
            readonly HashSet<byte[]> shared=[];
            // A dense test varies the first eight bytes of each logical
            // page. Retain its complete framing, digest and counter when
            // every other byte matches the stored, immutable template.
            const int Prefix=16+36+8;
            bool frozen;
            internal bool FailWrite;
            internal bool EndsInCheckpoint=>pages[^1].AsSpan().StartsWith("COMMIT01"u8);
            public override bool CanWrite=>!frozen && base.CanWrite;
            internal MemoryLog FreezeTo(string path)
            {
                var next=new MemoryLog(path){frozen=true};
                next.pages.AddRange(pages);
                templates.CopyTo(next.templates,0);
                next.shared.UnionWith(shared);
                return next;
            }
            public override long Length=>4096L*pages.Count;
            public override long Position {get;set;}
            public override void Flush(bool flushToDisk){}
            public override void Write(ReadOnlySpan<byte> bytes)
            {
                if(frozen)throw new InvalidOperationException("Frozen journal");
                if(FailWrite)throw new IOException("simulated log write failure");
                Require(Position==Length && bytes.Length%4096==0,"append aligned test records");
                bool record=bytes.StartsWith("BLOCK001"u8);
                int index=0;
                while(!bytes.IsEmpty)
                {
                    var page=bytes[..4096];
                    byte[]? repeated=record?templates[index]:null;
                    if(repeated!=null && page[..8].SequenceEqual(repeated.AsSpan(0,8)) &&
                        page[16..].SequenceEqual(repeated.AsSpan(16)))
                    {
                        Require(BinaryPrimitives.ReadInt64LittleEndian(page[8..])==Position,"log address");
                        pages.Add(repeated);
                    }
                    else if(index==0 && repeated!=null && page[Prefix..].SequenceEqual(repeated.AsSpan(Prefix)))
                    {
                        Require(BinaryPrimitives.ReadInt64LittleEndian(page[8..])==Position,"saved prefix address");
                        pages.Add(page[..Prefix].ToArray());
                    }
                    else
                    {
                        var copy=page.ToArray();
                        if(record && repeated==null)
                        {
                            Require(BinaryPrimitives.ReadInt64LittleEndian(page[8..])==Position,"template address");
                            templates[index]=copy;
                            shared.Add(copy);
                        }
                        pages.Add(copy);
                    }
                    bytes=bytes[4096..];Position+=4096;index++;
                }
            }
            public override int Read(Span<byte> buffer)
            {
                Require(Position%4096==0 && buffer.Length%4096==0,"aligned log read");
                int bytes=buffer.Length;
                while(!buffer.IsEmpty && Position<Length)
                {
                    var page=pages[(int)(Position/4096)];
                    if(page.Length==Prefix)templates[0]!.AsSpan(Prefix).CopyTo(buffer[Prefix..]);
                    page.CopyTo(buffer);
                    if(shared.Contains(page))BinaryPrimitives.WriteInt64LittleEndian(buffer[8..],Position);
                    buffer=buffer[4096..];Position+=4096;
                }
                return bytes-buffer.Length;
            }
        }

        static void Refused(WorkspaceTree tree,int status,Action action,string reason)
        {
            long generation=tree.Generation,length=tree.StoredBytes;
            try{action();}
            catch(WorkspaceRefused refusal)
            {
                Require(refusal.Status==status && !tree.Failed && tree.Generation==generation &&
                    tree.StoredBytes==length,"no append, publish or failure: "+reason);
                return;
            }
            throw new Exception("accepted "+reason);
        }

        // Legal v1 folder records fill an exact byte budget. The real parser
        // reconstructs the tree, so size checks must agree with Encode.
        static void Fill(WorkspaceLog log,WorkspaceContent root,int room)
        {
            var names=new List<WorkspaceName>();
            var contents=new List<WorkspaceContent>{root};
            int remaining=Limit-56-45-room-(19+100+65);
            while(remaining>0)
            {
                int n=remaining>817?Math.Min(817,remaining-70):remaining;
                int suffix=n-70;
                ulong key=First+(ulong)names.Count;
                string label=$"{names.Count:D5}-"+new string('界',suffix/3)+new string('A',suffix%3);
                names.Add(new(key,1,label,true,false));
                contents.Add(new(key,WorkspaceTree.Directory,1,1,1,1,null));
                remaining-=n;
            }
            ulong file=First+(ulong)names.Count;
            names.Add(new(file,1,new string('q',100),false,false));
            contents.Add(new(file,WorkspaceTree.Archive,1,1,1,1,WorkspaceData.Original(0)));
            log.Commit(new WorkspaceManifest(First+(ulong)names.Count,names.ToArray(),contents.ToArray()).Encode());
            Require(log.MetadataSize==Limit-room,"exact metadata budget");
        }

        static void CheckCallback(WorkspaceTree tree,string path,ulong offset,int status)
        {
            int stops=0;
            var fs=new WorkspaceFileSystem(tree,42,new MountCounters(),_=>stops++);
            Require(fs.Open(path,0,3,out var node,out var desc,out _,out _)==0,"open limit probe");
            var pin=GCHandle.Alloc(new byte[]{0x71},GCHandleType.Pinned);
            long before=tree.StoredBytes,generation=tree.Generation;
            try
            {
                int result=fs.Write(node,desc,pin.AddrOfPinnedObject(),offset,1,false,false,out uint written,out _);
                Require(result==status && written==0 && generation==tree.Generation && tree.StoredBytes==before,
                        "quota callback refused before append");
                Require(fs.Flush(node,desc,out _)==0 && !tree.Failed && stops==0,"refusal is nonterminal");
            }
            finally{pin.Free();fs.Cleanup(node,desc,path,0);fs.Close(node,desc);}
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Run(string root)
        {
            string path=Path.GetFullPath(Path.Combine(root,"fixtures","case_sensitive.img"));
            Require(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))==Pin,"workspace limit fixture");
            using var session=Session.Image(path);
            var source=session.Read(session.Inspect(session.Layout.Single()).Selection.Volumes.Single());
            Require(session.CheckSpace().Consistent,"workspace limit allocation review");
            string dir=Directory.CreateDirectory(Path.Combine(root,"scratch","limits-"+Guid.NewGuid().ToString("N"))).FullName;
            using(var file=new MemoryLog(Path.Combine(dir,"capacity")))
            using(var log=new WorkspaceLog(file,Pin,true))
            {
                long physical=64*17*4096;
                long space=(146L<<20)+physical-1;
                var tree=new WorkspaceTree(source,log,()=>space);
                var node=tree.Find(@"\empty")!;
                byte[] data=new byte[64*Page];
                Refused(tree,STATUS_DISK_FULL,()=>tree.Write(node,0,data),"physical record overhead");
                Require(WorkspaceData.Original(0).WriteCost(4036,1)==(1,8192L) &&
                    WorkspaceData.Original(Page).WriteCost(0,1)==(1,17*4096L),"partial page budget");
                space=Free;
                tree.Write(node,0,[1,2,3]);
                Require(log.MetadataSize==56+65+52,"first source file record");
                file.FailWrite=true;
                Reject<IOException>(()=>tree.Write(node,0,[7]),"log I/O must not become a quota rejection");
                Require(tree.Failed,"faulted log remains terminal");
            }

            CrossLegacyLimit(dir,source);
            RowChecks(dir,source);
            ReportedSpace(dir,source);

            using(var file=new MemoryLog(Path.Combine(dir,"pages")))
            using(var log=new WorkspaceLog(file,Pin,true))
            {
                var original=new WorkspaceTree(source,log,()=>Free);
                var info=original.Find(@"\empty")!.Info;
                var pages=new SortedDictionary<long,WorkspaceChunk>();
                const int capacity=WorkspaceData.MaxBlocks;
                Require(capacity==262_144 && (long)capacity*Page==16L<<30,"16 GiB page budget");
                for(int i=0;i<capacity;i++)pages.Add(i,log.Append([5]));
                var full=new WorkspaceData((long)capacity*Page,0,pages);
                log.Commit(new WorkspaceManifest(First,[],[info with{Data=full}]).Encode());
                var tree=new WorkspaceTree(source,log,()=>Free);
                var node=tree.Find(@"\empty")!;
                CheckCallback(tree,node.Path,(ulong)node.Length,STATUS_FILE_TOO_LARGE);
                Refused(tree,STATUS_FILE_TOO_LARGE,()=>tree.Write(node,node.Length-1,[1,2]),"mixed old and new pages");
                byte[] read=[0];
                Require(tree.Read(node,node.Length-Page,read)==1 && read[0]==5,"last committed page readable");
                tree.Write(node,0,[7]);
                Require(node.Info.Data!.BlockCount==capacity && tree.Read(node,0,read)==1 && read[0]==7,
                    "full table supports replacement");
                tree.Resize(node,node.Length-Page);
                tree.Write(node,node.Length,[8]);
                Require(node.Info.Data!.BlockCount==capacity,"truncation made room for a page");
                log.VerifyCommitted();
                var report=WorkspaceRecovery.ScanRecords(file,log.Generation,log.FileBytes,default,null);
                Require(report.Original==report.Prefix && report.Prefix.Length==64,"full v2 recovery snapshot scan");
                var replay=tree.Replay(source);
                Require(replay.Read(replay.Find(node.Path)!,full.Length-Page,read)==1 && read[0]==8,
                    "last page survives replay at capacity");
            }

            using(var file=new MemoryLog(Path.Combine(dir,"metadata")))
            using(var log=new WorkspaceLog(file,Pin,true))
            {
                var original=new WorkspaceTree(source,log,()=>Free);
                Fill(log,original.Root.Info,117);
                var tree=new WorkspaceTree(source,log,()=>Free);
                var a=tree.Find(@"\hardlink")!;
                var b=tree.Find(@"\dir\file")!;
                var empty=tree.Find(@"\empty")!;
                var folder=tree.Root.Children!.Values.First(n=>n.Key==First);
                Refused(tree,STATUS_DISK_FULL,()=>tree.Create("\\"+new string('x',54),true,0),"folder over by one");
                Refused(tree,STATUS_DISK_FULL,()=>tree.Create(@"\x",false,0,4096),"empty file fits but declared data does not");
                Refused(tree,STATUS_DISK_FULL,()=>tree.Overwrite(a,0,true,Page+4096),"declared rows would not fit after truncation");
                tree.CheckEmptyAllocation(a,Page); // exactly one row and one new file header fit
                tree.CheckGrowth(a,Page);
                Refused(tree,STATUS_DISK_FULL,()=>tree.CheckGrowth(a,Page+4096),"two suffix rows would not fit");
                tree.CanDelete(b);
                b.DeletePending=true;
                Refused(tree,STATUS_DISK_FULL,()=>tree.Overwrite(a,0,true,Page),"pending alias and parent charge precede truncation");
                Refused(tree,STATUS_DISK_FULL,()=>tree.CheckGrowth(a,Page),"pending alias and parent precede growth");
                Refused(tree,STATUS_DISK_FULL,()=>tree.Write(a,0,[1]),"reserve deletion and parent touch");
                Refused(tree,STATUS_DISK_FULL,()=>tree.Create(@"\x",true,0),"pending source parent also needs 45 bytes");
                b.DeletePending=false;
                tree.Write(a,0,[2]);
                Require(log.MetadataSize==Limit && !tree.CanStoreBasic(empty) && tree.CanStoreBasic(b),
                    "exact fit, source record charged only once");
                var probe=new WorkspaceFileSystem(tree,42,new MountCounters(),msg=>throw new Exception(msg));
                Require(probe.GetVolumeInfo(out var exhausted)==0 && exhausted.FreeSize==0 &&
                    tree.FreeBytes>0,"full metadata reports no space despite a healthy backing drive");
                Require(probe.Open(empty.Path,0,3,out _,out _,out _,out _)==STATUS_DISK_FULL,
                    "refuse writes that cannot store implicit cleanup attributes");
                Require(probe.Open(empty.Path,0,1,out var n,out var d,out _,out _)==0,
                    "read-only handles unaffected by exhausted metadata quota");
                probe.Cleanup(n,d,empty.Path,0);
                probe.Close(n,d);
                CheckCallback(tree,b.Path,Page,STATUS_DISK_FULL);
                tree.CheckGrowth(b,Page);
                Refused(tree,STATUS_DISK_FULL,()=>tree.CheckGrowth(b,Page+4096),"no room for next append row");
                Refused(tree,STATUS_DISK_FULL,()=>tree.Basic(empty,0,1,0,0,0),"new attributes at limit");
                Refused(tree,STATUS_DISK_FULL,()=>tree.Resize(empty,3),"new data descriptor");
                Refused(tree,STATUS_DISK_FULL,()=>tree.CanDelete(a),"hard link tombstone");
                Refused(tree,STATUS_DISK_FULL,()=>tree.Create(@"\unpublished",false,0),"new name");
                byte[] read=[0];
                Require(tree.Read(b,0,read)==1 && read[0]==2,"other name retains old commit");
                tree.Write(b,0,[3]);
                Require(log.MetadataSize==Limit && tree.Read(a,0,read)==1 && read[0]==3,"full manifest allows replacement");
                var fileNode=tree.Find("\\"+new string('q',100))!;
                tree.Rename(fileNode,@"\hardlink",true);
                Require(log.MetadataSize==Limit-73 && tree.Find(@"\hardlink")==fileNode &&
                    tree.Read(b,0,read)==1 && read[0]==3,"combined rename funds tombstone but keeps remaining link");
                tree.Resize(b,0);
                Require(log.MetadataSize==Limit-73-52,"last page removed");
                tree.Rename(folder,@"\short",false);
                tree.Create(@"\new",false,0);
                tree.Delete(empty);
                var reopened=tree.Replay(source);
                Require(reopened.Find(@"\new")!=null && reopened.Find(@"\empty")==null &&
                    reopened.Find(@"\short")?.Key==First && reopened.Find(b.Path)?.Length==0,
                    "space reclaimed and namespace survives replay");
            }
            var clean=WorkspaceData.Original(0);
            foreach(int size in Enumerable.Range(0,1025).Select(units=>units*4096))
                Require(WorkspaceTree.AllocationCost((ulong)size)==clean.WriteCost(0,size),
                    "dense request matches actual append cost "+size);
            Console.WriteLine("PASS 1,025 allocation costs and preflight before a full manifest");
            int count=0;
            foreach(long start in new[]{1L,4036,4096,Page-1,Page,Page+1,Page*2-19,(25L<<30)+93})
            foreach(bool onDisk in new[]{false,true})
            {
                var rows=new SortedDictionary<long,WorkspaceChunk>();
                long last=(start-1)/Page;
                if(last>0)rows.Add(0,new(4096,1,Pin));
                if(onDisk)rows.Add(last,new(8192,(int)(start-last*Page),Pin));
                var data=new WorkspaceData(start,onDisk?0:start,rows);
                foreach(int n in Enumerable.Range(0,257).Select(x=>x*4096))
                {
                    ulong end=((ulong)start+4095 & ~4095UL)+(ulong)n;
                    Require(WorkspaceTree.GrowthCost(data,end)==data.WriteCost(start,(int)((long)end-start)),
                        "append allocation agrees with page-by-page write cost");
                    count++;
                }
            }
            const long edge=long.MaxValue-4095;
            var high=WorkspaceData.Original(edge-4096);
            Require(WorkspaceTree.GrowthCost(high,(ulong)edge)==high.WriteCost(edge-4096,4096),
                "no overflow near maximum file position");
            Console.WriteLine($"PASS {count} inherited, local and sparse append costs plus maximum offset");
            Require(Directory.GetFiles(dir).All(f=>new FileInfo(f).Length==0),"large samples stayed in memory");
            Console.WriteLine("PASS workspace quota: pre-append refusal, precise manifest and page limits, recovery");
        }
    }
}

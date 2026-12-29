using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void WorkspaceIdentityTests(string root)
    {
        const string timeline="F66C3127DC608C90241FEAF477C80BB14BA52D1668C42EDE1A6E1C2ADABB26D7";
        const string apple="8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2";
        string demoPath=Path.Combine(root,"sample","DemoTimeline.apfs");
        string casePath=Path.Combine(root,"fixtures","case_sensitive.img");
        byte[] Fixed(string path,string sha)
        {
            using var image=new ImageSource(path);
            Require(image.Length==4194304,"fixed identity input size");
            byte[] bytes=new byte[4194304];
            image.Read(0,bytes);
            Require(Convert.ToHexString(SHA256.HashData(bytes))==sha,"fixed identity input SHA-256");
            return bytes;
        }
        var demo=Fixed(demoPath,timeline);
        var fixture=Fixed(casePath,apple);
        var dir=Directory.CreateDirectory(Path.GetFullPath(Path.Combine(root,"scratch","identity-"+Guid.NewGuid().ToString("N")))).FullName;
        string Sample(string name,byte[] bytes)
        {
            string path=Path.Combine(dir,name);
            using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            stream.Write(bytes);
            return path;
        }
        Catalog Select(Session session,ulong? xid=null)
        {
            var view=session.Inspect(session.Layout.Single(),xid);
            return session.Read(view.Selection.Volumes.Single());
        }
        string Bound(Session session,string sha)
        {
            var c=Select(session);
            Reject<InvalidOperationException>(()=>session.WorkspaceIdentity(),"space review required");
            Require(session.CheckSpace().Consistent && !c.Partial,"allocation map accepted");
            List<ScanProgress> reports=[];
            string key=session.WorkspaceIdentity(progress:new OnLocalProgress(reports.Add));
            Require(key.Length==64 && key.All(char.IsAsciiHexDigit) && key==key.ToUpperInvariant() &&
                session.ImageCheck?.StoredSha256==sha.ToLowerInvariant(),"full source digest and uppercase binding");
            Require(reports.Any(x=>x.Step=="读取镜像文件" && x.Count==x.Total) &&
                reports[^1].Count==1+c.Root.Descendants().Count() && reports[^1].Total==reports[^1].Count,
                "complete source and exact BFS count");
            Require(session.WorkspaceIdentity()==key && !session.Failed,"stable recheck");
            return key;
        }

        string baseline;
        using(var session=Session.Demo())
        {
            Reject<InvalidOperationException>(()=>session.WorkspaceIdentity(),"selection missing");
            baseline=Bound(session,timeline);
            Require(baseline=="D6FEC7E04E890C5DB2008FEF6B6F67C5C0FEACA5E5D2B9A68A9139B0C149AF3A","demo v1 binding");
            Require(session.Catalog!.Allocations is {Complete:false,Conflicts:0} &&
                session.Catalog.SpaceReview is {Consistent:true,ComparedStreams:9},"demo bitmap despite absent extent reference tree");
            using var stop=new CancellationTokenSource();
            Reject<OperationCanceledException>(()=>session.WorkspaceIdentity(stop.Token,
                new OnLocalProgress(_=>stop.Cancel())),"cancel before scanning");
            Require(!session.Failed && session.WorkspaceIdentity()==baseline,"cancel leaves source readable");

            // 仅替换该会话测试目录内存中的枚举顺序，磁盘上的演示镜像不变。
            var entries=(Entry[])session.Catalog.Root.Children;
            var saved=entries[0];
            try
            {
                (entries[0],entries[1])=(entries[1],entries[0]);
                Require(session.WorkspaceIdentity()!=baseline,"different Windows traversal changes binding");
                entries[1]=entries[0];
                Reject<InvalidDataException>(()=>session.WorkspaceIdentity(),"ambiguous duplicate projection");
            }
            finally{entries[1]=entries[0];entries[0]=saved;}
            Require(session.WorkspaceIdentity()==baseline,"restored in-memory projection");
            bool switched=false;
            Reject<InvalidOperationException>(()=>session.WorkspaceIdentity(progress:new OnLocalProgress(_=>
            {
                if(switched)return;
                switched=true;
                session.CheckSpace();
            })),"reentrant review publication cannot be mixed");
            Require(switched && session.WorkspaceIdentity()==baseline,"unchanged fresh review accepted");
            // 仅在测试目录对象上注入快照标记，检查早期拒绝路径。
            var current=session.Catalog;
            current.Snapshot=new Snapshot(session.Active!.Selection,current.Volume,
                new Blocks(new BufferSource(demo),4096,1024),15,"test",0,null,0);
            Reject<InvalidOperationException>(()=>session.WorkspaceIdentity(),"snapshot marker");
        }

        using(var session=Session.Image(demoPath))
        {
            Require(Bound(session,timeline)==baseline,"same source in another file");
            Require(Select(session,16).Historical,"explicit older checkpoint");
            Reject<InvalidOperationException>(()=>session.WorkspaceIdentity(),"no workspace on historical checkpoint");
        }
        using(var session=Session.Image(casePath))
        {
            string id=Bound(session,apple);
            Require(id=="07F4E01C2BF5F3500DB1CD9D4D8C131E72D1303AF399586588C32F40A3E929F3" &&
                session.Catalog!.Stats.MultiNameFiles==1 &&
                session.Catalog.Root.Descendants().Any(e=>e.Renamed) &&
                session.Catalog.Root.Descendants().Any(e=>e.Kind==EntryKind.Special && !e.Readable),
                "case-sensitive volume, hard links, projected names and read-only placeholders");
        }

        byte[] changed=(byte[])demo.Clone();
        changed[^1]^=1;
        using(var session=Session.Image(Sample("unreferenced.apfs",changed)))
        {
            string id=Bound(session,Convert.ToHexString(SHA256.HashData(changed)));
            Require(id!=baseline && session.Catalog!.Stats.ReadableFiles==11 &&
                session.Catalog.Volume.Xid==20,"byte outside visible data changes binding");
        }
        using(var session=Session.Image(Sample("wrapped.dmg",new UdifSample(demo).Build())))
        {
            Require(session.ImageInfo!=null && Select(session).Stats.ReadableFiles==11,"same logical demo inside UDIF");
            Reject<NotSupportedException>(()=>session.WorkspaceIdentity(),"reject wrapped source");
        }
        // 用与 tools/sparse-cases.py 相同的单页索引，仅保存非零分片。
        const int band=65536;
        byte[] sparse=new byte[4096+8*band];
        "sprs"u8.CopyTo(sparse);
        void Big(int at,int value)=>System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(sparse.AsSpan(at),value);
        Big(4,3);Big(8,band/512);Big(12,1);Big(16,demo.Length/512);Big(32,demo.Length/512);
        int slot=0;
        for(int i=0;i<demo.Length/band;i++)
        {
            var data=demo.AsSpan(i*band,band);
            if(!data.ContainsAnyExcept((byte)0))continue;
            Big(64+slot*4,i+1);
            data.CopyTo(sparse.AsSpan(4096+slot++*band,band));
        }
        using(var session=Session.Image(Sample("wrapped.sparseimage",sparse)))
        {
            Require(session.SparseInfo!=null && Select(session).Stats.ReadableFiles==11,"same demo in sparse image");
            Reject<NotSupportedException>(()=>session.WorkspaceIdentity(),"reject sparse wrapper");
        }
        using(var session=new Session(new BufferSource(demo),"test","test"))
        {
            Select(session);
            Require(session.CheckSpace().Consistent,"equivalent memory source");
            Reject<NotSupportedException>(()=>session.WorkspaceIdentity(),"require held image handle");
        }
        byte[] damaged=(byte[])demo.Clone();
        damaged[9*4096+72]^=1;
        using(var session=Session.Image(Sample("partial.apfs",damaged)))
        {
            Require(Select(session).Partial,"invalid space manager");
            Reject<InvalidDataException>(()=>session.WorkspaceIdentity(),"reject partial directory");
        }
        // 保持空闲块总数不变，只把已有文件占用的块与空闲块互换。
        var conflict=(byte[])fixture.Clone();
        foreach(int block in new[]{93,1000})conflict[78*4096+block/8]^=(byte)(1<<(block%8));
        using(var session=Session.Image(Sample("blocked.img",conflict)))
        {
            Select(session);
            Require(session.CheckSpace() is {Consistent:false,BlockedFiles:1,CountMismatches:0},"allocation conflict");
            Reject<InvalidDataException>(()=>session.WorkspaceIdentity(),"reject conflicting bitmap");
        }
        Console.WriteLine("PASS workspace identity: current plain image, complete digest, ordered projection and allocation gates");
    }
}

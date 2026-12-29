using Apfs.Core;
using Apfs.Export;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
namespace Apfs.Tests;

internal static partial class Suite
{
    public static void StreamClaimChecks(string root)
    {
        const string original="fb0d34965f5915fe644ad9f952ee4f2e7e393b4e1c63bbc1f123b46869b347aa";
        const string healthy="c8b4a2788a0ca0e98edd099ce65d97005784f71b42c204595fcd59f09f9349fd";
        const string linked="59277d20be495ed2436c1198cb3ffb91af45d645d5cbac80b136ad3b32bfd5cb";
        var references=File.ReadAllBytes(Path.Combine(root,"sample","References.apfs"));
        var sample=File.ReadAllBytes(Path.Combine(root,"fixtures","case_sensitive.img"));
        Require(Convert.ToHexString(SHA256.HashData(references))=="57486668F7636A34E354EE017DBC131FA48413EC206B3A6D0B937C1B5E05BCB4",
            "仅使用已核对的双卷区段样本");
        Require(Convert.ToHexString(SHA256.HashData(sample))=="8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2",
            "仅使用已核对的硬链接样本");
        int passed=0,failed=0;
        void Check(string label,Action run)
        {
            try{run();passed++;Console.WriteLine("通过  "+label);}
            catch(Exception ex){failed++;Console.WriteLine($"失败  {label}  {ex.Message}");}
        }
        void Reference(string label,Action<Catalog,Entry,Entry> check,long? length=null,long allocation=4096,
            bool clone=false,bool mix=false,uint? refs=null,int? wrongOwnerPage=null)
        {
            Check(label,()=>
            {
                byte[] image=(byte[])references.Clone();
                var leaf=image.AsSpan(52*4096,4096);
                if(length.HasValue)
                {
                    WriteUInt64LittleEndian(leaf[(3354+8)..],3001);
                    WriteInt64LittleEndian(leaf[(3354+100)..],length.Value);
                    WriteInt64LittleEndian(leaf[(3354+108)..],allocation);
                    WriteInt64LittleEndian(leaf[(3354+124)..],length.Value);
                }
                if(clone)
                {
                    WriteUInt64LittleEndian(leaf[(3734+48)..],0x400);
                    WriteUInt64LittleEndian(leaf[(3354+48)..],0x410);
                }
                if(mix)WriteUInt64LittleEndian(leaf[(3682+4)..],3001);
                if(refs.HasValue || length==32)ClaimRecords(image,refs,length==32);
                FixtureChecksum(leaf);
                if(wrongOwnerPage is int page)
                {
                    var physical=image.AsSpan(page*4096,4096);
                    int offset=4096-(page==73?60:20)+8;
                    Require(ReadUInt64LittleEndian(physical[offset..])==3001,"物理归属对照位置");
                    WriteUInt64LittleEndian(physical[offset..],9000);
                    FixtureChecksum(physical);
                }
                using var source=new BufferSource(image);
                var volume=new Container(source).OpenBest();
                var tree=volume.Read(volume.Volumes.Last());
                var a=tree.Find("打开我.txt")!;
                var b=tree.Find("共享.bin")!;
                Require(a.ObjectId==3001 && b.ObjectId==3003 && tree.Stats.RegularInodes==5 &&
                    tree.Log.Count("tree.branch")==0 && tree.Log.Count("tree.count")==0,"测试目录和原有文件编号完整");
                check(tree,a,b);
                var other=tree.Find("二段.bin")!;
                Require(other.Readable && tree.ComputeHash(other)==healthy && !tree.Faulted,"无关文件仍能按原哈希读取");
                using var output=new MemoryStream();
                Require(VerifiedCopy.Transfer(other.Length,(offset,data)=>tree.Read(other,offset,data),
                    null,output,new byte[4096],_=>{},default)==healthy && output.Length==8192,
                    "复制引擎可传输未冲突的文件");
            });
        }
        void Conflict(Catalog tree,Entry a,Entry b)
        {
            Require(tree.NeedsAttention && !a.Readable && !b.Readable,
                $"整个冲突组必须拒读，现有可读状态为 {a.Readable} 与 {b.Readable}，归属为 {a.Allocation} 与 {b.Allocation}");
            ClaimDenied(tree,a);
            ClaimDenied(tree,b);
        }
        Reference("同一流的正文长度不同",Conflict,length:148);
        Reference("同一流长度相同但分配量不同",Conflict,length:32,allocation:8192);
        Reference("克隆标记和引用数不能掩盖长度冲突",Conflict,length:148,clone:true,refs:2);
        Reference("两个 inode 只有一次有效引用",Conflict,length:32,clone:true,refs:1);
        Reference("已知物理归属错误的正文禁止传输",(tree,a,_)=>ClaimDenied(tree,a),wrongOwnerPage:74);
        Reference("已知物理归属错误的属性禁止传输",(tree,a,_)=>
        {
            Require(tree.ComputeHash(a)==original && a.Resource!=null,"仅拒绝出错的资源分支");
            ClaimDenied(tree,a,a.Resource!);
        },wrongOwnerPage:73);
        Reference("独立正文与独立资源分支",(tree,a,b)=>
        {
            Require(!tree.NeedsAttention && a.Allocation==AllocationCheck.Matched && b.Allocation==AllocationCheck.Shared &&
                tree.ComputeHash(a)==original && a.Resource is {Readable:true} &&
                tree.ComputeHash(a,attribute:a.Resource)=="8fb6c6b849e7e32fc4cd8dbf170a3aa70f1d3327aa1ec7847895cc34ef668fc8",
                "原本独立的正文和资源分支保持可读");
        });
        foreach(bool clone in new[]{false,true})
            Reference(clone?"标记克隆共享流且缺少引用记录":"未标记的相同流且缺少引用记录",(tree,a,b)=>
            {
                foreach(var file in new[]{a,b})
                {
                    Require(file.Allocation!=AllocationCheck.Matched,"没有足够依据声称独占匹配");
                    if(file.Readable)Require(tree.ComputeHash(file)==original,"共享流的正文一致");
                }
            },length:32,clone:clone);
        Reference("引用数与两个克隆主体一致",(tree,a,b)=>
        {
            Require(a.Readable && b.Readable && a.Allocation!=AllocationCheck.Matched &&
                b.Allocation!=AllocationCheck.Matched && tree.ComputeHash(a)==original && tree.ComputeHash(b)==original,
                "共享逻辑流可以只对应一条物理引用");
        },length:32,clone:true,refs:2);
        foreach(uint? refs in new uint?[]{null,1})
            Reference(refs==null?"资源分支误指正文且缺少引用记录":"资源分支误指有引用记录的正文",(tree,a,b)=>
            {
                Require(tree.NeedsAttention && a.Resource?.Readable!=true,"资源分支不可返回正文开头的字节");
                if(a.Resource!=null)ClaimDenied(tree,a,a.Resource);
                if(a.Readable)Require(refs==1 && tree.ComputeHash(a)==original,"仅在有正文引用依据时保留正确正文");
                else ClaimDenied(tree,a);
                Require(b.Readable && tree.ComputeHash(b)=="411062c675b8ddc340d18edca08e0c8c6e9d7b1784a932eefc5a97f0ebe54767",
                    "无关的共享文件保持可读");
            },mix:true,refs:refs);

        foreach(uint refs in new uint[]{1,0,2})
            Check($"同一 inode 的两个硬链接，流引用数为 {refs}",()=>
            {
                var image=(byte[])sample.Clone();
                var leaf=image.AsSpan(196*4096,4096);
                Require(ReadUInt32LittleEndian(leaf[2338..])==1,"原始数据流引用数为一");
                WriteUInt32LittleEndian(leaf[2338..],refs);
                FixtureChecksum(leaf);
                using var source=new BufferSource(image);
                var tree=Open(source);
                var names=new[]{tree.Find("dir/file")!,tree.Find("hardlink")!};
                foreach(var e in names)
                {
                    Require(e.ObjectId==20 && e.VisibleNames==2 && e.Inode?.LinkCount==2,"硬链接仍指向同一主体");
                    if(refs==0)ClaimDenied(tree,e);
                    else Require(e.Readable && tree.ComputeHash(e)==linked &&
                        (e.Allocation==AllocationCheck.Matched)==(refs==1),"硬链接不能重复计数或冒充已核对的独占流");
                }
                Require(!tree.Faulted && (refs!=1 || !tree.NeedsAttention) && (refs!=0 || tree.NeedsAttention),
                    "原始硬链接不误报，零引用拒读不影响整卷");
            });
        Require(failed==0,$"数据流归属回归有 {failed} 组失败，{passed} 组通过");
    }

    // 复制计划和复制引擎使用同一个读取入口。仅写入内存，不触发目标卷扫描。
    static void ClaimDenied(Catalog tree,Entry file,MacAttribute? attribute=null)
    {
        Require(!(attribute?.Readable??file.Readable) &&
            (attribute==null?file.Allocation:attribute.Allocation)!=AllocationCheck.Matched,"受限流不可标为匹配");
        Reject<IOException>(()=>tree.Read(file,0,new byte[1],attribute),"禁止直接读取冲突流");
        Reject<IOException>(()=>tree.ComputeHash(file,attribute:attribute),"禁止计算冲突流哈希");
        var plan=new CopyPlan(tree,[file],includeAttributes:true);
        Require(!plan.Parts.Any(p=>p.Attribute==attribute && p.Readable) &&
            (attribute!=null || plan is {Files:0,Unavailable:1}),"复制计划不得允许冲突流");
        using var output=new MemoryStream();
        Reject<IOException>(()=>VerifiedCopy.Transfer(Math.Max(1,attribute?.Length??file.Length),
            (offset,span)=>tree.Read(file,offset,span,attribute),null,output,new byte[4096],_=>{},default),
            "复制时也拒绝冲突流");
        Require(output.Length==0,"没有复制任何冲突数据");
    }

    // 只在内存根叶中为 3001 插入类型 6 记录。共用同一流时移去 3003 的原区段记录。
    static void ClaimRecords(byte[] image,uint? refs,bool removeOld)
    {
        const int block=4096;
        var page=new TreePage(image.AsMemory(52*block,block),52,true,false);
        var rows=new List<(byte[] Key,byte[] Value)>();
        for(int i=0;i<page.Count;i++)
        {
            var key=page.Key(i);
            ulong tag=ReadUInt64LittleEndian(key);
            if(removeOld && tag==(8UL<<60|3003UL))continue;
            if(refs.HasValue && tag==(8UL<<60|3001UL))
                rows.Add((BitConverter.GetBytes(6UL<<60|3001UL),BitConverter.GetBytes(refs.Value)));
            rows.Add((key.ToArray(),page.Value(i).ToArray()));
        }
        Require(rows.Count==page.Count+(refs.HasValue?1:0)-(removeOld?1:0),"按流号插入和移除记录");
        var leaf=image.AsSpan(52*block,block);
        leaf[56..^40].Clear();
        int table=8*rows.Count,keys=0,values=0,slot=56;
        WriteInt32LittleEndian(leaf[36..],rows.Count);
        WriteUInt16LittleEndian(leaf[42..],(ushort)table);
        foreach(var (key,value) in rows)
        {
            values+=value.Length;
            WriteUInt16LittleEndian(leaf[slot..],(ushort)keys);
            WriteUInt16LittleEndian(leaf[(slot+2)..],(ushort)key.Length);
            WriteUInt16LittleEndian(leaf[(slot+4)..],(ushort)values);
            WriteUInt16LittleEndian(leaf[(slot+6)..],(ushort)value.Length);
            key.CopyTo(leaf[(56+table+keys)..]);
            value.CopyTo(leaf[(block-40-values)..]);
            keys+=key.Length;slot+=8;
        }
        WriteUInt16LittleEndian(leaf[44..],(ushort)keys);
        WriteUInt16LittleEndian(leaf[46..],checked((ushort)(block-40-values-56-table-keys)));
        WriteInt64LittleEndian(leaf[^16..],rows.Count);
    }
}

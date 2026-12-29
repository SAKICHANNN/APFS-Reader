using Apfs.Reader.Images;
using Apfs.Core;
using Apfs.Mount;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    public static void LabEditsTests(string root)
    {
        var fixture=File.ReadAllBytes(Path.Combine(root,"fixtures","case_sensitive.img"));
        const string pin="8E7AE7CB2B6D27C48F465635D000AA4A5004CBC21CF5777B681F7369C414CCC2";
        Require(Convert.ToHexString(SHA256.HashData(fixture))==pin,"catalog pinned sample");
        byte[] Block(int n)=>fixture.AsSpan(n*4096,4096).ToArray();
        static ulong U(byte[] bytes,int pos=0)=>ReadUInt64LittleEndian(bytes.AsSpan(pos));
        static uint W(byte[] bytes,int pos)=>ReadUInt32LittleEndian(bytes.AsSpan(pos));
        static ushort H(byte[] bytes,int pos)=>ReadUInt16LittleEndian(bytes.AsSpan(pos));
        static ulong Tag(ulong oid,ulong kind)=>(kind<<60)|oid;
        static bool Equal(ImageTreeRecord[] a,ImageTreeRecord[] b)=>a.Length==b.Length &&
            a.Zip(b).All(p=>p.First.Key.SequenceEqual(p.Second.Key) && p.First.Value.SequenceEqual(p.Second.Value));
        var map=ImageTree.Decode(ImageTreeKind.ObjectMap,194,4,new Dictionary<ulong,byte[]>{{194,Block(194)}});
        var pages=map.Records.ToDictionary(r=>U(r.Key),r=>Block((int)U(r.Value,8)));
        var tree=ImageTree.Decode(ImageTreeKind.Catalog,1028,4,pages);
        var input=tree.Records;
        var edit=new LabEdits(input);
        input[0].Key[0]^=1;input[^1].Value[0]^=1;
        Require(Equal(tree.Records,edit.Records) && edit.Contents.Count==0 && edit.NextObjectId==66,
            "all 129 original keys and values identical at entry");
        ImageTreeRecord[] Rows(ulong id,ulong kind)=>edit.Records.Where(r=>U(r.Key)==Tag(id,kind)).ToArray();
        byte[] Inode(ulong id)=>Rows(id,3).Single().Value;
        InodeInfo Info(ulong id)=>InodeInfo.Parse(Inode(id));
        byte[] Link(ulong parent,string name)=>Rows(parent,9)
            .Single(r=>r.Key.SequenceEqual(ImageTree.DirectoryKey(parent,name))).Value;
        void Refused(Action action,string why)
        {
            var before=edit.Records;
            var data=edit.Contents;
            ulong next=edit.NextObjectId;
            Reject<InvalidDataException>(action,why);
            var after=edit.Contents;
            Require(Equal(before,edit.Records) && next==edit.NextObjectId && data.Count==after.Count &&
                data.All(p=>after[p.Key].SequenceEqual(p.Value)),"rejection must have no side effects: "+why);
        }

        void CheckStream(ulong id,int length,ulong written)
        {
            var inode=Inode(id);
            Require(U(inode,8)==id && U(inode,48)==0x8000 && W(inode,68)==0 && H(inode,92)==(length==0?1:2) &&
                inode[96]==4 && inode[97]==2 && H(inode,94)==inode.Length-(length==0?100:104),"inode header and XF span");
            Require(!Rows(id,8).Any() && edit.Contents[id].Length==length,"old extents removed, new content pending");
            if(length==0)
            {
                Require(Rows(id,6).Length==0,"empty file has no stream owner");
                return;
            }
            Require(inode[100]==8 && inode[101]==32 && H(inode,102)==40 && U(inode,inode.Length-40)==(ulong)length &&
                U(inode,inode.Length-32)==(ulong)((length+4095)/4096)*4096 && U(inode,inode.Length-24)==0 &&
                U(inode,inode.Length-16)==written && W(Rows(id,6).Single().Value,0)==1,"stream allocation, writes and owner");
        }

        var initial=Info(2);
        ulong dir=edit.CreateDirectory(2,"手记");
        ulong sub=edit.CreateDirectory(dir,"五月");
        ulong old=edit.CreateFile(sub,"稿件");
        byte[] payload=Enumerable.Range(0,4097).Select(i=>(byte)(i%251)).ToArray();
        ulong file=edit.CreateFile(dir,"临时.tmp",payload);
        var created=Info(file);
        Require(dir==66 && sub==67 && old==68 && file==69 && edit.NextObjectId==70 &&
            Info(2).ChildCount==initial.ChildCount+1 && Info(2).WriteGeneration==initial.WriteGeneration+1 &&
            Info(dir).ChildCount==2 && Info(sub).ChildCount==1 && Info(dir).ModeOctal=="040755" &&
            created is {ModeOctal:"100644",LinkCount:1,Owner:99,Group:99,WriteGeneration:1} &&
            created.Created.Utc!=null && created.Created==created.Accessed && created.Created==created.Changed &&
            created.Created==created.Modified,"IDs, modes, timestamps and exact child counts");
        CheckStream(old,0,0);CheckStream(file,4097,4097);
        payload[0]^=1;
        edit.Contents[file][1]^=1;
        Inode(file)[0]^=1;
        Require(edit.Contents[file].AsSpan(0,2).SequenceEqual(new byte[]{0,1}) && U(Inode(file))==dir,
            "caller arrays are detached");
        var membership=Link(dir,"临时.tmp");
        edit.Rename(file,dir,"保存 📝.txt");
        Require(Link(dir,"保存 📝.txt").SequenceEqual(membership) && Info(dir).ChildCount==2 &&
            Info(file).Modified==created.Modified && Info(file).WriteGeneration==2,"rename same parent keeps date_added");
        Refused(()=>edit.Rename(file,sub,"稿件"),"implicit overwrite");
        edit.Rename(file,sub,"稿件",true);
        Require(U(Link(sub,"稿件"))==file && U(Inode(file))==sub && Info(sub).ChildCount==1 && Info(dir).ChildCount==1 &&
            U(Link(sub,"稿件"),8)==Info(file).Changed.Word && Rows(old,3).Length==0 && !edit.Contents.ContainsKey(old),
            "cross-directory replacement uses destination time, removes displaced inode");
        edit.Write(file,"truncated"u8);
        CheckStream(file,9,4106);
        edit.Write(file,[]);
        CheckStream(file,0,0);
        edit.Write(file,"保存"u8);
        CheckStream(file,6,6);
        Refused(()=>edit.Delete(dir),"nonempty directory");
        Refused(()=>edit.Rename(dir,sub,"cycle"),"descendant as parent");
        Refused(()=>edit.Rename(file,dir,"五月",true),"replacement of directory");
        Refused(()=>edit.Rename(sub,sub,"x"),"self as parent");
        edit.Rename(sub,19,"移入");
        Require(Info(19).ChildCount==31 && Info(dir).ChildCount==0 && U(Inode(sub))==19 &&
            U(Link(19,"移入"))==sub && U(Inode(file))==sub,"move populated directory, preserve child identities");
        edit.Delete(dir);
        Require(Info(2).ChildCount==initial.ChildCount && Rows(dir,3).Length==0 && edit.NextObjectId==70,
            "delete empty directory, never recycle IDs");
        Console.WriteLine("PASS  APFS create, move, replace, per-inode generation, truncate, clear and delete");

        // Inode 20 owns one data stream and has two sibling-backed names.
        var beforeHardlink=edit.Records;
        edit.Write(20,"new shared content"u8);
        CheckStream(20,18,34);
        Require(Info(20) is {LinkCount:2,WriteGeneration:3} && U(Link(2,"hardlink"))==20 && U(Link(19,"file"))==20,
            "original hard link pair targets one updated inode");
        static bool Untouched(ImageTreeRecord r)=>U(r.Key)!=Tag(20,3) && U(r.Key)!=Tag(20,8);
        Require(Equal(beforeHardlink.Where(Untouched).ToArray(),edit.Records.Where(Untouched).ToArray()),
            "all other raw records, including both name, sibling, map and stream reference records, byte-identical");
        foreach(ulong id in new ulong[]{2,3,16,17,19,20,23,30,32,33,34,36,45,63,64,65,9999})
        {
            Refused(()=>edit.Delete(id),"protected delete "+id);
            Refused(()=>edit.Rename(id,2,"new-name"),"protected move "+id);
            if(id!=20)Refused(()=>edit.Write(id,[1]),"nonordinary or protected write "+id);
        }
        foreach(ulong parent in new ulong[]{3,16,20,33,9999})
            Refused(()=>edit.CreateDirectory(parent,"new"),"cannot use parent "+parent);
        Refused(()=>edit.Rename(file,2,"hardlink",true),"hard link cannot be replaced");
        Refused(()=>edit.Rename(file,19,"xattr-small",true),"xattr file cannot be replaced");
        Refused(()=>edit.Write(20,new byte[4194305]),"cannot fit even without metadata");
        foreach(string name in new[]{"",".","..","a/b","bad\0name","\ud800",new string('x',964),"dir","hardlink"})
            Refused(()=>edit.CreateFile(2,name),"invalid or occupied drec");
        ulong composed=edit.CreateFile(2,"é");
        Refused(()=>edit.CreateFile(2,"e\u0301"),"same normalized name");
        Refused(()=>edit.Rename(composed,2,"e\u0301",true),"do not guess canonical renames");
        edit.CreateFile(2,"13976149490633136");
        Refused(()=>edit.CreateFile(2,"30014987371679333"),"distinct names in one hash bucket");
        Refused(()=>edit.Rename(composed,2,"30014987371679333",true),"replace cannot bypass hash refusal");
        ulong lower=edit.CreateFile(2,"a"),upper=edit.CreateFile(2,"A");
        Require(lower!=upper && U(Link(2,"a"))==lower && U(Link(2,"A"))==upper,"APFS case sensitivity");
        uint rootCount=(uint)Info(2).ChildCount!;
        edit.Rename(upper,2,"a",true);
        Require(Info(2).ChildCount==rootCount-1 && U(Link(2,"a"))==upper && !edit.Contents.ContainsKey(lower),
            "same-parent replacement decrements once");
        edit.Delete(upper);
        edit.Write(18,[1,2,3]);
        edit.Rename(18,19,"former-empty");
        edit.Delete(18);
        Require(!edit.Contents.ContainsKey(18) && !Rows(18,3).Any() && !Rows(18,6).Any(),"retire pending original");
        edit.Rename(25,2,"重命名");
        edit.Delete(26);
        Console.WriteLine("PASS  hard links, protected records, collisions, exact refusal rollback and ordinary removals");

        var output=edit.Records;
        var plan=ImageTree.Plan(ImageTreeKind.Catalog,output);
        var ids=Enumerable.Range(4096,plan.PageCount).Select(i=>(ulong)i).ToArray();
        var decoded=ImageTree.Decode(ImageTreeKind.Catalog,ids[0],5,plan.Encode(5,ids)).Records;
        Require(Equal(output,decoded),"edited records survive node encoding and decoding");
        // Stand in for future allocator output using disjoint fictitious page
        // numbers only. No checkpoint or physical allocation is implied.
        var published=decoded.ToList();
        ulong block=300;
        foreach(var part in edit.Contents.Where(p=>p.Value.Length!=0))
        {
            var key=new byte[16];var value=new byte[24];
            WriteUInt64LittleEndian(key,Tag(part.Key,8));
            WriteUInt64LittleEndian(value,4096);
            WriteUInt64LittleEndian(value.AsSpan(8),block++);
            published.Add(new(key,value));
        }
        var again=new LabEdits(published,edit.NextObjectId);
        Require(again.Contents.Count==0 && Equal(again.Records,ImageTree.Plan(ImageTreeKind.Catalog,published).Records),
            "reopen represented streams and keep allocated extents unchanged");
        again.Rename(file,2,"moved");
        Require(again.Records.Any(r=>U(r.Key)==Tag(file,8)),"rename retains extent");
        again.Delete(file);
        Require(!again.Records.Any(r=>U(r.Key)==Tag(file,8)),"delete retires extent");
        Require(again.CreateFile(2,"later")==edit.NextObjectId,"persist high water mark");
        void Bad(Action<ImageTreeRecord[]> mutate,string why)
        {
            var bad=tree.Records;
            mutate(bad);
            Reject<InvalidDataException>(()=>new LabEdits(bad),why);
        }
        static byte[] Value(ImageTreeRecord[] rows,ulong id,ulong type=3)=>rows.Single(r=>U(r.Key)==Tag(id,type)).Value;
        Bad(rows=>Value(rows,20,6)[0]=2,"shared stream count");
        Bad(rows=>Value(rows,20,8)[8]=93,"overlap with system data extent");
        Bad(rows=>Value(rows,20)[8]=31,"conflicting private owner");
        Bad(rows=>Value(rows,20)[56]=1,"hard link count mismatch");
        Bad(rows=>Value(rows,18)[48]|=16,"clone");
        Bad(rows=>Value(rows,18)[100]^=1,"wrong primary name");
        Bad(rows=>Value(rows,2)[56]++,"parent count mismatch");
        Bad(rows=>Value(rows,21,12)[0]++,"damaged sibling map");
        Bad(rows=>Value(rows,32,4)[5]++,"changed unsupported attribute");
        Reject<InvalidDataException>(()=>new LabEdits(tree.Records,65),"reused next ID");
        Reject<InvalidDataException>(()=>new LabEdits(output,edit.NextObjectId),"missing pending extents");
        var wrap=tree.Records;
        WriteUInt32LittleEndian(Value(wrap,18).AsSpan(64),uint.MaxValue);
        var counter=new LabEdits(wrap);
        counter.Write(18,[1]);
        Require(W(Value(counter.Records,18),64)==0,"APFS generation wraps");
        Require(Convert.ToHexString(SHA256.HashData(fixture))==pin,"source fixture unchanged");
        Console.WriteLine($"PASS  encoded tree, reopened stream plans, malformed seeds and generation wrap · {count} checks");
    }
}

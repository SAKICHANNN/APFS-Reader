using Apfs.Core;
using Apfs.Export;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Synchronous hooks create deterministic orderings, including a policy
    // change after the last source byte and before the destination rename.
    internal static void AccessTransitionTests(string root)
    {
        var target=Path.GetFullPath(Path.Combine(root,"copy-test",Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(target);
        using var original=new BufferSource(File.ReadAllBytes(Path.Combine(root,"sample","Demo.apfs")));
        var volume=Open(original).Volume;
        const int block=4096;
        List<string> failures=[];
        void Check(bool test,string name)
        {
            Console.WriteLine((test?"PASS  ":"FAILED  ")+name);
            if(!test)failures.Add(name);
        }
        (Catalog Catalog,Entry Main,Entry Other,BufferSource Source,Action Deny) Make(bool attribute=false)
        {
            byte[] bytes=new byte[32*block];
            bytes.AsSpan(4*block,3*block).Fill(0x95);
            var input=new BufferSource(bytes);
            var media=new Blocks(input,block,bytes.Length/block);
            var parent=new Entry(null,"","",2,EntryKind.Folder,0,null,null,null,null);
            ExtentData Store(int at)=>new([new(0,at*block,block)],block,bytes.Length,block,policy:media.Access);
            var primary=new Entry(parent,"first.bin","first.bin",35,EntryKind.File,block,null,null,Store(4),null);
            if(attribute)primary.Attributes=[new MacAttribute(MacAttribute.ResourceName,block,Store(5),null)];
            var other=new Entry(parent,"second.bin","second.bin",36,EntryKind.File,block,null,null,Store(6),null);
            parent.Populate([primary,other]);
            var catalog=new Catalog(media,volume,new(),parent,new(2,1,1,2,0,2,2,1,0,2*block),false,
                ct=>ct.ThrowIfCancellationRequested(),new(true,1,2,2,0,0,0,"fixture"),DetachedIndex.Empty,[]);
            var conflict=new IndexCoverage([attribute?5L:4L],block,null);
            void Deny()=>catalog.Access.Protect(catalog,conflict,volume.Xid+1,default);
            return (catalog,primary,other,input,Deny);
        }
        foreach(bool attr in new[]{false,true})
        {
            var (cat,entry,other,src,deny)=Make(attr);
            using(src)
            {
                src.ReadTrace=(_,_)=>{src.ReadTrace=null;deny();};
                byte[] dst=Enumerable.Repeat((byte)0x4d,77).ToArray();
                bool stopped=false;
                try{cat.Read(entry,0,dst,entry.Resource);}catch(IOException){stopped=true;}
                Check(stopped && dst.All(x=>x==0) && !cat.Faulted &&
                    (attr?!entry.Resource!.Readable && entry.Readable:!entry.Readable),"deny completed read and clear bytes, extra="+attr);
                cat.Read(other,0,dst);
                Check(dst.All(x=>x==0x95),"unrelated file remains available, extra="+attr);
            }
            var hash=Make(attr);
            using(hash.Source)
            {
                bool stopped=false;
                try{hash.Catalog.ComputeHash(hash.Main,default,_=>hash.Deny(),hash.Main.Resource);}
                catch(IOException){stopped=true;}
                Check(stopped && !hash.Catalog.Faulted,"hash withheld after final progress callback, extra="+attr);
            }
        }

        var outdated=Make();
        using(outdated.Source)
        {
            var plan=new CopyPlan(outdated.Catalog,[outdated.Main]);
            int before=Directory.GetFileSystemEntries(target).Length;
            outdated.Deny();
            bool stopped=false;
            try{VerifiedCopy.Run(plan,target,allowUncertain:true);}
            catch(Exception ex)when(ex is IOException or InvalidOperationException){stopped=true;}
            Check(stopped && Directory.GetFileSystemEntries(target).Length==before,"stale plan refused before output even with consent");
        }
        foreach(bool last in new[]{false,true})
        {
            var item=Make();
            using(item.Source)
            {
                int reads=0;
                // Progress notifications are throttled for 100 ms. This delay
                // schedules a real notification; the test asserts it happened.
                item.Source.ReadTrace=(_,_)=>{if(++reads==2)Thread.Sleep(135);};
                int callbacks=0;
                var progress=new CopyObserver(p=>
                {
                    if(p.Stage==(last?CopyStage.Finalizing:CopyStage.Rereading))
                    {
                        callbacks++;
                        item.Deny();
                    }
                });
                var result=VerifiedCopy.Run(new CopyPlan(item.Catalog,[item.Main]),target,progress);
                string final=Path.Combine(result.Folder,"文件",item.Main.Name);
                Check(callbacks==1 && !result.Complete && !result.Stable && result.Error!=null &&
                    (last?result.Verified==1 && File.Exists(final):result.Verified==0 && !File.Exists(final)),
                    last?"completed file retained but batch cannot be stable after late denial":
                         "late denial after second read prevents publishing the file");
                Check(File.Exists(result.Manifest) && !item.Catalog.Faulted,"preserve interrupted batch evidence");
            }
        }
        Require(failures.Count==0,"access transitions\n"+string.Join("\n",failures));
    }
}

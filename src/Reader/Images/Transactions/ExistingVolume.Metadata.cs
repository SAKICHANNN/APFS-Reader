using Apfs.Core;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        byte[] Clone(int block,ulong oid)
        {
            var copy=source.Page(block).ToArray();
            W64(copy,8,oid);W64(copy,16,xid);
            return copy;
        }

        ImageTreeRecord MapEntry(ulong oid,int page)=>new(Words(oid,xid),Words((ulong)B<<32,(ulong)page));

        int[] WriteTree(ImageTree plan,ulong[]? virtualIds=null)
        {
            int[] pages=new int[plan.PageCount];
            for(int i=0;i<pages.Length;i++)pages[i]=TakePage();
            var ids=virtualIds??pages.Select(i=>(ulong)i).ToArray();
            var content=plan.Encode(xid,ids);
            for(int i=0;i<pages.Length;i++)Stage(PublicationStage.Objects,pages[i],content[ids[i]]);
            return pages;
        }

        int ObjectMap(long old,IEnumerable<ImageTreeRecord> entries,bool sequential)
        {
            var tree=ImageTree.Plan(ImageTreeKind.ObjectMap,entries,16,16,sequentialInsert:sequential);
            int root=WriteTree(tree)[0];
            int at=TakePage();
            var header=Clone((int)old,(ulong)at);
            W64(header,48,(ulong)root);
            Seal(header);
            Stage(PublicationStage.Objects,at,header);
            return at;
        }

        (int Map,ulong High) Objects()
        {
            var volume=source.Volume;
            var nx=source.Page((int)source.Checkpoint.Block);
            ulong high=nx.U64(88);
            var plan=PlanCatalog();
            // Preserve only the virtual root. No child ID from a previous
            // generation can silently be recycled for a different node.
            var ids=new ulong[plan.PageCount];
            Need(high<=Mask-(ulong)ids.Length,"object id exhaustion");
            ids[0]=volume.RootId;
            for(int i=1;i<ids.Length;i++)ids[i]=high++;
            int[] pages=WriteTree(plan,ids);
            int refsRoot=WriteTree(PlanReferences())[0];
            int omap=ObjectMap(volume.ObjectMap,ids.Select((oid,i)=>MapEntry(oid,pages[i])),source.volumeSequential);
            // Count the volume's data and metadata before adding the
            // container-owned APSB and container OMAP objects.
            ulong added=(ulong)allocated.Count,freed=(ulong)(ReleaseCount-source.containerPages);
            Need(freed<=volume.AllocatedBlocks,"volume allocation underflow");
            int header=TakePage();
            var b=Clone((int)volume.Block,volume.Id);
            W64(b,64,stamp+2);
            W64(b,88,volume.AllocatedBlocks-freed+added);
            W64(b,128,(ulong)omap);
            W64(b,144,(ulong)refsRoot);
            W64(b,176,nextFile);W64(b,184,files);W64(b,192,folders);
            Need(U(b,224)<=ulong.MaxValue-added && U(b,232)<=ulong.MaxValue-freed,"volume counter overflow");
            W64(b,224,U(b,224)+added);W64(b,232,U(b,232)+freed);
            W64(b,256,stamp);
            ReadOnlySpan<byte> writer="APFS Reader image lab"u8;
            // Preserve the seven most recent other mount records.
            if(!b.AsSpan(320,writer.Length).SequenceEqual(writer) || b[320+writer.Length]!=0)
                b.AsSpan(320,7*48).CopyTo(b.AsSpan(368));
            b.AsSpan(320,32).Clear();
            writer.CopyTo(b.AsSpan(320));
            W64(b,352,stamp+1);W64(b,360,xid);
            if(U(b,992)!=0)W64(b,992,xid);
            Seal(b);
            Stage(PublicationStage.Objects,header,b);
            int map=ObjectMap(source.Checkpoint.ObjectMap,[MapEntry(volume.Id,header)],source.containerSequential);
            return (map,high);
        }
    }
}

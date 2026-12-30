using Apfs.Core;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        // Coalesce adjacent pages only within the same retirement version.
        static IEnumerable<DeferredRun> Runs(ulong version,IEnumerable<int> sorted)
        {
            int start=0,width=0;
            foreach(int p in sorted)
            {
                if(width==0 || p!=start+width)
                {
                    if(width!=0)yield return new(version,start,width);
                    start=p;width=0;
                }
                width++;
            }
            if(width!=0)yield return new(version,start,width);
        }

        static byte[] Bits(bool[] held)
        {
            byte[] result=new byte[B];
            for(int i=0;i<held.Length;i++)
                if(held[i])result[i/8]|=(byte)(1<<(i%8));
            return result;
        }

        void Space(byte[] sm,int ipTarget,int mainTarget)
        {
            var a=source.allocation;
            // Keep the last live objects and the generation preceding them.
            // Release older runs only in the new map. They cannot have
            // been selected for this transaction by TakePage.
            DeferredRun[] pending=[..a.Main.Runs.Where(r=>r.Xid==xid-1),..Runs(xid,released)];
            var main=ImageTree.EncodeQueue(a.Main,pending,xid,a.First,source.BlockCount);
            main.Descriptor.CopyTo(sm,240);
            Stage(PublicationStage.Space,mainTarget,main.Root);
            var held=a.Held.ToArray();
            foreach(var run in a.Main.Runs)
                if(run.Xid<xid-1)held.AsSpan(run.Start,run.Count).Clear();
            foreach(int n in allocated)Hold(held,n,1);
            int free=held.Count(bit=>!bit);
            Need(free>=Math.Max(16,source.BlockCount/100),"insufficient copy-on-write reserve");
            W64(sm,72,(ulong)free);

            var pool=new bool[6];
            var deferred=new List<DeferredRun>();
            void Keep(Allocation current,ulong version)
            {
                int[] pair=[current.Cib,current.Bitmap];
                Array.Sort(pair);
                foreach(int page in pair)Hold(pool,page-a.Pool,1);
                deferred.AddRange(Runs(version,pair));
            }
            if(source.prior!=null)Keep(source.prior.allocation,xid-1);
            Keep(a,xid);
            var ip=ImageTree.EncodeQueue(a.Internal,deferred.ToArray(),xid,a.Pool,a.First);
            ip.Descriptor.CopyTo(sm,200);
            Stage(PublicationStage.Space,ipTarget,ip.Root);
            int Next()
            {
                int index=Array.IndexOf(pool,false);
                Need(index>=0,"internal pool full");
                pool[index]=true;
                return a.Pool+index;
            }
            int cib=Next(),bitmap=Next();
            W64(sm,(int)source.Page(a.Manager).U32(80),(ulong)cib);
            var index=Clone(a.Cib,(ulong)cib);
            W64(index,40,xid);W32(index,60,(uint)free);W64(index,64,(ulong)bitmap);
            Seal(index);
            Stage(PublicationStage.Space,bitmap,Bits(held));
            Stage(PublicationStage.Space,cib,index);

            ReadOnlySpan<byte> old=source.Page(a.Manager);
            int active=a.Slot-a.PoolMap,head=old.U16(320),tail=old.U16(322);
            int links=(int)old.U32(332);
            W16(sm,320,old.U16(links+2*head));
            W16(sm,322,active);
            W16(sm,links+2*tail,active);
            W16(sm,links+2*head,ushort.MaxValue);
            W64(sm,(int)old.U32(324),xid);
            W16(sm,(int)old.U32(328),head);
            Stage(PublicationStage.Space,a.PoolMap+head,Bits(pool));
        }

        void Rotate(int containerMap,ulong high)
        {
            var a=source.allocation;
            var previous=source.Page((int)source.Checkpoint.Block);
            int d=(int)previous.U32(128),data=(int)previous.U32(132);
            int descriptors=(int)previous.U32(104),dataPages=(int)previous.U32(108);
            int mapAt=1+d,nxAt=1+(d+1)%descriptors;
            int dataBase=1+descriptors;
            var targets=new Dictionary<int,int>();
            var map=Clone(a.Map,(ulong)mapAt);
            var oldMap=source.Page(a.Map);
            for(int i=0;i<4;i++)
            {
                int field=72+40*i,old=(int)oldMap.U64(field);
                int offset=(old-dataBase+dataPages-(int)previous.U32(144))%dataPages;
                int address=dataBase+(data+offset)%dataPages;
                Need(offset<4 && targets.TryAdd(old,address),"ephemeral ring copy");
                W64(map,field,(ulong)address);
            }
            var reap=Clone(a.Reaper,previous.U64(168));
            Seal(reap);
            Stage(PublicationStage.Space,targets[a.Reaper],reap);
            var sm=Clone(a.Manager,previous.U64(152));
            Space(sm,targets[a.InternalRoot],targets[a.MainRoot]);
            Seal(sm);
            Stage(PublicationStage.Space,targets[a.Manager],sm);
            Seal(map);
            Stage(PublicationStage.Map,mapAt,map);

            var nx=Clone((int)source.Checkpoint.Block,1);
            W64(nx,88,high);W64(nx,96,xid+1);
            W32(nx,128,(uint)((d+2)%descriptors));
            W32(nx,132,(uint)((data+4)%dataPages));
            W32(nx,136,(uint)d);W32(nx,144,(uint)data);
            W64(nx,160,(ulong)containerMap);
            ulong checksums=source.Page(0).U64(984);
            ulong added=(ulong)(allocated.Count-payload.Count+7);
            Need(checksums<ulong.MaxValue-added,"checksum counter overflow");
            W64(nx,984,checksums+added);
            Seal(nx);
            Stage(PublicationStage.Checkpoint,nxAt,nx);
            byte[] primary=nx.ToArray();
            W64(primary,984,checksums+added+1);
            Seal(primary);
            Stage(PublicationStage.Clean,0,primary);
        }
    }
}

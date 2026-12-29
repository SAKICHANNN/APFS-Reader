using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Stored members isolate addressing from codec correctness. Distinguish
    // a bad index returning the right slice by accident from actual wrong bytes.
    internal static void ResourceIndexTests()
    {
        const int unit=65536,head=256;
        int missed=0,wrong=0,denied=0;
        void Exercise(int codec)
        {
            bool old=codec==4;
            const int count=1031,tail=17;
            int length=(count-1)*unit+tail;
            int table=old?head+8:0,width=old?8:4,origin=old?head+4:0;
            int edge=(4096-table)/width;
            int minimum=table+count*width+(old?0:4);
            int gapAt=minimum+(edge-2)*(unit+1),gap=old?113:0;
            var fork=new byte[minimum+length+count+gap];
            int At(int n)=>table+n*width;
            void Put(int at,int value)=>WriteInt32LittleEndian(fork.AsSpan(at),value);
            void Big(int at,int value)=>WriteInt32BigEndian(fork.AsSpan(at),value);
            byte Pattern(int n)=>(byte)(n*47%251+1);
            if(old)
            {
                Big(0,head);Big(4,fork.Length);Big(8,fork.Length-head);Big(12,0);
                Big(head,fork.Length-origin);Put(head+4,count);
            }
            int pos=minimum;
            for(int i=0;i<count;i++)
            {
                if(pos==gapAt)pos+=gap;
                int n=i==count-1?tail:unit;
                Put(At(i),pos-origin);
                if(old)Put(At(i)+4,n+1);
                fork[pos++]=old?(byte)0xff:(byte)0xcc;
                fork.AsSpan(pos,n).Fill(Pattern(i));
                pos+=n;
            }
            if(!old)Put(At(count),pos);
            Require(pos==fork.Length && At(edge)==4096,"synthetic fork and page geometry");
            byte[] clean=fork[..minimum];
            int Original(int member)=>ReadInt32LittleEndian(clean.AsSpan(At(member)));
            Compression OpenFork()=>new(codec,new TestResource(),fork.Length,length);
            using var source=new BufferSource(fork);
            int unreadable=-1;
            source.ReadTrace=(offset,size)=>
            {
                bool Hits(int point)=>offset<=point && offset+size>point;
                if(gap>0 && offset<gapAt+gap && offset+size>gapAt)
                    throw new Exception("read crossed unclaimed legacy gap");
                if(Hits(unreadable))throw new IOException("synthetic unreadable byte");
            };

            var valid=OpenFork();
            var whole=new byte[length];
            valid.Read(source,0,whole);
            for(int i=0;i<count;i++)
                Require(whole.AsSpan(i*unit,i==count-1?tail:unit).IndexOfAnyExcept(Pattern(i))<0,
                    "each whole-read member has the declared bytes");
            void Compare(int start,int n)
            {
                var slice=new byte[n];
                valid.Read(source,start,slice);
                Require(slice.AsSpan().SequenceEqual(whole.AsSpan(start,n)),"random read agrees with whole "+start);
            }
            Compare(0,1);
            Compare(edge*unit-1,unit+2);
            Compare((edge-2)*unit-1,2);
            Compare(16*unit-3,20*unit+9);
            Compare(length-tail-1,tail+1);
            Compare(length-1,1);
            Compare(length,0);
            var random=new Random(1707+codec);
            for(int i=0;i<64;i++)
            {
                int at=random.Next(length);
                Compare(at,Math.Min(random.Next(1,unit*2),length-at));
            }
            foreach(long at in new long[]{-1,length,long.MaxValue})
                Reject<InvalidDataException>(()=>valid.Read(source,at,new byte[1]),"outside the logical file");
            Reject<InvalidDataException>(()=>valid.Read(source,length-1,new byte[2]),"read across EOF");
            // Unrequested payload bytes must not be read to validate metadata.
            unreadable=Original(2)+origin;
            Compare(length-1,1);
            Reject<IOException>(()=>valid.Read(source,2*unit,new byte[1]),"unreadable requested payload");
            unreadable=-1;
            Console.WriteLine($"PASS  codec={codec} whole, random, 4 KiB index boundary, gap={gap}, tail={tail}, payload isolation");

            var scratch=new byte[length];
            void MustReject(string name,int member,Action damage,bool warm=false,bool full=false,bool fault=false)
            {
                var data=OpenFork();
                int start=full?0:member*unit;
                var dst=scratch.AsSpan(0,full?length:1);
                if(warm)
                {
                    data.Read(source,start,dst);
                    Require(dst.SequenceEqual(whole.AsSpan(start,dst.Length)),"valid index before same-length mutation");
                }
                damage();
                try
                {
                    dst.Clear();
                    data.Read(source,start,dst);
                    missed++;
                    bool changed=!dst.SequenceEqual(whole.AsSpan(start,dst.Length));
                    if(changed)wrong++;
                    Console.WriteLine($"FAIL  codec={codec} {name} member={member} warm={warm} full={full} "+
                        $"wrongBytes={changed} expected={whole[start]:X2} actual={dst[0]:X2}");
                }
                catch(InvalidDataException){denied++;}
                catch(IOException)when(fault){denied++;}
                finally{clean.CopyTo(fork,0);unreadable=-1;}
            }

            // Local overlap, including the four-entry type 10 failure pattern.
            void Local()
            {
                Put(At(2),Original(0));
                if(!old)Put(At(3),Original(1));
            }
            // Even a three-member window centred on the requested member looks
            // valid. The illegal jump is outside that window and across a page.
            void Remote()
            {
                for(int i=0;i<(old?3:4);i++)Put(At(edge-1+i),Original(3+i));
            }
            MustReject("local-alias",2,Local);
            MustReject("local-whole",0,Local,full:true);
            MustReject("remote-whole",0,Remote,full:true);
            foreach(int member in new[]{0,edge-1,edge,edge+1,count-1})
                MustReject("remote-alias",member,Remote);
            MustReject("replace-after-read",edge,Remote,warm:true);
            MustReject("replace-remote-after-read",0,Remote,warm:true);
            MustReject("unreadable-remote-index",0,()=>unreadable=At(edge),fault:true);
            MustReject("unreadable-after-read",0,()=>unreadable=At(edge),warm:true,fault:true);
            MustReject("table-first",count-1,()=>Put(At(0),minimum-origin-1));
            MustReject("table-last",0,()=>Put(old?At(count-1)+4:At(count),old?tail+2:fork.Length-1));
            MustReject("zero-length-at-page",0,()=>Put(old?At(edge)+4:At(edge+1),old?0:Original(edge)));
            MustReject("overlong-at-page",count-1,()=>Put(old?At(edge)+4:At(edge+1),old?unit+4097:Original(edge)+unit+4097));
            if(old)
            {
                MustReject("legacy-count",edge,()=>Put(head+4,count-1));
                MustReject("legacy-truncated-resource",0,()=>Big(head,fork.Length-origin-1));
                MustReject("legacy-map-overlap",0,()=>{Big(4,head+16);Big(12,8);});
            }
            else MustReject("first-past-table",edge,()=>Put(0,minimum+1));
            // No damaged index or payload from one case leaks into the next.
            Compare(edge*unit,1);
        }
        Exercise(10);
        Exercise(4);
        Console.WriteLine($"INDEX  rejected={denied} acceptedInvalid={missed} wrongSlices={wrong}");
        Require(missed==0,"invalid or unavailable resource indexes must reject every nonempty slice");
    }
}

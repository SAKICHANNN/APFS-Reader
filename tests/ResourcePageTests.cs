using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Tests;

internal static partial class Suite
{
    // Sixteen full descriptor pages and a one-member page. Only metadata is
    // resident. The physical slot, not the descriptor under test, determines
    // the synthetic payload, including a spare slot in the legacy layout.
    sealed class VirtualPageFork:Content
    {
        internal const int Unit=65536,Page=2048,Count=16*Page+1,Moving=2*Page+3;
        const int Head=256,Stride=Unit+1,Tail=7;
        internal const long Logical=(Count-1L)*Unit+Tail;
        readonly bool old;
        readonly byte[] index;
        readonly int table,origin;
        internal readonly long Stored;
        internal int Deny=-1,SharedHits,PayloadCalls;
        internal bool ChangeSharedWord;
        internal long IndexRead;

        internal VirtualPageFork(bool legacy)
        {
            old=legacy;
            table=old?Head+8:0;
            origin=old?Head+4:0;
            index=new byte[Slot(Count)+(old?0:4)];
            Stored=Start(Count-1)+Tail+1;
            void Big(int at,long value)=>WriteUInt32BigEndian(index.AsSpan(at),checked((uint)value));
            if(old)
            {
                Big(0,Head);Big(4,Stored);Big(8,Stored-Head);Big(12,0);
                Big(Head,Stored-origin);Put(Head+4,Count);
            }
            for(int i=0;i<Count;i++)
            {
                SetStart(i,0);
                if(old)Put(Slot(i)+4,i==Count-1?Tail+1:Stride);
            }
            if(!old)Put(Slot(Count),Stored);
        }

        int Physical(int member)=>old && member>Moving?member+1:member;
        long Start(int member)=>index.Length+(long)Physical(member)*Stride;
        internal int Slot(int member)=>table+member*(old?8:4);
        void Put(int at,long value)=>WriteUInt32LittleEndian(index.AsSpan(at),checked((uint)value));
        internal void SetStart(int member,int delta)=>Put(Slot(member),Start(member)-origin+delta);
        internal Compression Reader()=>new(old?4:10,this,Stored,Logical);
        static byte Pattern(int slot)=>(byte)(1+slot*43%251);
        internal byte Expected(int member,bool spare=false)=>Pattern(Physical(member)+(spare?1:0));

        internal override void Read(ISource source,long offset,Span<byte> data)
        {
            Bounds.Require(Stored,offset,data.Length);
            if(data.Length>1<<20)throw new Exception("single physical request over 1 MiB");
            if(offset<index.Length)
            {
                if(offset+data.Length>index.Length)throw new Exception("index read leaked into a payload");
                if(offset<=Deny && Deny<offset+data.Length)throw new IOException("synthetic index read failure");
                Interlocked.Add(ref IndexRead,data.Length);
                index.AsSpan((int)offset,data.Length).CopyTo(data);
                int shared=Slot(Page);
                if(ChangeSharedWord && offset<=shared && offset+data.Length>=shared+4 &&
                    Interlocked.Increment(ref SharedHits)==2)
                {
                    var word=data[(shared-(int)offset)..];
                    WriteUInt32LittleEndian(word,ReadUInt32LittleEndian(word)+1);
                }
                return;
            }
            Interlocked.Increment(ref PayloadCalls);
            while(!data.IsEmpty)
            {
                long relative=offset-index.Length;
                int slot=(int)(relative/Stride),at=(int)(relative%Stride);
                int n=Math.Min(Stride-at,data.Length);
                data[..n].Fill(Pattern(slot));
                if(at==0)data[0]=old?(byte)0xff:(byte)0xcc;
                offset+=n;
                data=data[n..];
            }
        }
    }

    internal static void ResourcePageTests()
    {
        const int unit=VirtualPageFork.Unit,page=VirtualPageFork.Page,last=VirtualPageFork.Count-1;
        const int moving=VirtualPageFork.Moving;
        const long length=VirtualPageFork.Logical;
        using var source=new BufferSource([]);
        foreach(bool legacy in new[]{false,true})
        {
            var fork=new VirtualPageFork(legacy);
            Require(length>int.MaxValue && fork.Stored>int.MaxValue,"logical and physical offsets pass signed 32 bits");
            void Check(Compression reader,long at,int n,bool spare=false)
            {
                byte[] bytes=new byte[n];
                reader.Read(source,at,bytes);
                for(int i=0;i<n;)
                {
                    int member=checked((int)((at+i)/unit));
                    int take=Math.Min(n-i,unit-(int)((at+i)%unit));
                    byte expected=fork.Expected(member,spare && member==moving);
                    Require(bytes.AsSpan(i,take).IndexOfAnyExcept(expected)<0,"virtual member "+member);
                    i+=take;
                }
            }
            const long boundary=(long)page*unit;
            const long lastStart=(long)last*unit;
            var first=fork.Reader();
            fork.Deny=fork.Slot(last);
            Reject<IOException>(()=>first.Read(source,unit+17,new byte[1]),"cold random read misses last index page");
            Require(fork.PayloadCalls==0,"no body before all descriptor pages pass");
            fork.Deny=-1;
            Check(first,boundary-7,31);
            Check(first,2*boundary-1,2);
            Check(first,lastStart-1,8);
            Check(first,length-1,1);
            Check(first,boundary-8*unit+19,1<<20);
            Check(first,(long)moving*unit-3,unit+9);

            // A cold request for the tail must still compare earlier page
            // boundaries. Both modern pages are individually plausible.
            var bad=fork.Reader();
            int before=fork.PayloadCalls;
            if(legacy)fork.SetStart(page,-1);
            else fork.ChangeSharedWord=true;
            Reject<InvalidDataException>(()=>bad.Read(source,lastStart,new byte[1]),"inconsistent boundary across pages");
            Require(fork.PayloadCalls==before && (legacy || fork.SharedHits==2),"reject before body delivery");
            fork.ChangeSharedWord=false;
            fork.SetStart(page,0);
            Check(bad,lastStart,7);

            // After a proof, a nonzero seek checks only touched pages. Starting
            // at zero must revisit even the far end of the descriptor table.
            long earlier=fork.IndexRead;
            fork.Deny=fork.Slot(last);
            Check(first,boundary+unit,1);
            Require(fork.IndexRead-earlier is >0 and <=17000,"bounded warm single-page read");
            Reject<IOException>(()=>first.Read(source,0,new byte[1]),"a fresh pass must reread remote metadata");
            fork.Deny=-1;

            // Legacy can move a whole member into the spare slot without an
            // overlap. Modern +1 preserves the table shape, not both body
            // lengths. Ask for an unaffected sibling on that same page.
            long target=(long)(legacy?moving:moving+4)*unit;
            Check(first,target,1);
            fork.SetStart(moving,legacy?unit+1:1);
            Check(fork.Reader(),target,1,legacy);
            before=fork.PayloadCalls;
            Reject<InvalidDataException>(()=>first.Read(source,target,new byte[1]),"warm target page changed");
            Reject<InvalidDataException>(()=>first.Read(source,0,new byte[1]),"fresh pass changed elsewhere");
            Require(fork.PayloadCalls==before,"a changed table must not dispatch a payload request");
            fork.SetStart(moving,0);

            // Several callers share the same cold decoder and immutable source.
            var shared=fork.Reader();
            Parallel.For(0,64,new ParallelOptions{MaxDegreeOfParallelism=4},i=>
            {
                if(i%8==0)Check(shared,0,1);
                else Check(shared,(1L+i%16)*boundary-9,16);
            });
            Console.WriteLine($"PASS  resource pages codec={(legacy?4:10)}, {last+1} members, 2 GiB boundary, cold and warm proof, shared seeks");
        }
        Require(source.Reads==0,"all test reads were synthetic");
    }
}

using static System.Buffers.Binary.BinaryPrimitives;
using static Apfs.Mount.WorkspaceManifest;

namespace Apfs.Mount;

// A hint for the delta writer, never a substitute for manifest decoding.
// A create or delete can move the names and content records by different
// amounts. Walk the two sorted tables once, matching rows by kind and key.
// No per-file dictionary or arbitrary substring search is needed.
internal struct WorkspaceAlignment
{
    struct Rows
    {
        int names,contents,end;
        internal int Start;
        internal bool Content;
        internal ulong Key;

        internal Rows(ReadOnlySpan<byte> input)
        {
            if(input.Length<Envelope || !HasSignature(input))return;
            int a=ReadInt32LittleEndian(input[16..]),b=ReadInt32LittleEndian(input[20..]);
            const int cap=BlankVolumeAdmission.StandaloneItems;
            if(a is <0 or >cap || b is <0 or >cap+1)return;
            names=a;
            contents=b;
            end=24;
        }

        internal bool Next(ReadOnlySpan<byte> input)
        {
            Start=end;
            int room=input.Length-32-Start;
            if(names>0)
            {
                if(room<NameBytes)return false;
                end+=NameBytes;
                end+=ReadUInt16LittleEndian(input[(end-2)..]);
                names--;
            }
            else
            {
                if(contents<=0 || room<ContentBytes)return false;
                Content=true;
                end+=ContentBytes;
                switch(input[end-1])
                {
                    case 0:break;
                    case 1:
                        if(room<FileSize(0))return false;
                        int count=ReadInt32LittleEndian(input[(Start+FileSize(0)-4)..]);
                        if(count is <0 or >WorkspaceData.WideBlocks)return false;
                        end=Start+FileSize(count);
                        break;
                    default:return false;
                }
                contents--;
            }
            if(end>input.Length-32)return false;
            Key=ReadUInt64LittleEndian(input[Start..]);
            return true;
        }

        internal bool Seek(ReadOnlySpan<byte> input,int at)
        {
            while(end<=at)if(!Next(input))return false;
            return true;
        }
    }

    Rows previous,current;
    bool done;
    internal WorkspaceAlignment(ReadOnlySpan<byte> source,ReadOnlySpan<byte> target)
    {
        previous=new(source);
        current=new(target);
    }

    internal int Offset(ReadOnlySpan<byte> source,ReadOnlySpan<byte> target,int at)
    {
        if(done || at<24)return 0;
        if(!current.Seek(target,at)){done=true;return 0;}
        while(previous.Start==0 || !previous.Content && current.Content ||
            previous.Content==current.Content && previous.Key<current.Key)
            if(!previous.Next(source)){done=true;return 0;}
        return previous.Content==current.Content && previous.Key==current.Key
            ?previous.Start-current.Start:0;
    }
}

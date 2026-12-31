using Apfs.Reader;
using Apfs.Reader.Transactions;
using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Tests;

internal static partial class Suite
{
    static string RecordHash(ReadOnlySpan<byte> value)=>Convert.ToHexString(SHA256.HashData(value));

    static byte[] RecordImage(ExistingVolume model)
    {
        var bytes=new byte[checked((int)model.Length)];
        model.CopyTo(0,bytes);
        return bytes;
    }

    public static void ExistingChangeRecord()
    {
        int start=count,probes=0,mixed=0,headers=0;
        byte[] source=HoleSource();
        for(int i=3;i<=7;i++)
        {
            var old=new ExistingVolume(source);
            var body=ExistingBody(71+i,7*Bs+241+i);
            var publication=new Publication(new(old,16,body,ExistingStamp+(ulong)i*1000));
            byte[] target=publication.Snapshot(PublicationStage.Clean);
            var record=publication.Capture();
            var wire=record.Bytes;
            string pin=record.Sha256;
            Require(wire.Length==Bs+publication.Transfers().Length*(2*Bs+8) && wire.Length<source.Length &&
                RecordHash(wire)==pin && publication.Capture().Bytes.SequenceEqual(wire),"stable bounded record");
            byte[] current=source.ToArray();
            void Check(PublicationStage at)
            {
                probes++;
                var resumed=Publication.Recover(current,wire,pin);
                Require(resumed.LastCompatibleStage>=at && resumed.AtOriginal==current.SequenceEqual(source) &&
                    resumed.AtRevised==current.SequenceEqual(target),
                    "compatible global barrier "+at);
                Require(RecordImage(resumed.Original).SequenceEqual(source) &&
                    RecordImage(resumed.Revised).SequenceEqual(target) &&
                    Contents(resumed.Revised.View,HoleFile).SequenceEqual(body),
                    "both reconstructed images "+at);
            }
            Check(PublicationStage.Blank);
            foreach(var stage in Enum.GetValues<PublicationStage>().Skip(1))
            {
                byte[] after=publication.Snapshot(stage);
                var sectors=publication.Pages(stage)
                    .SelectMany(block=>Enumerable.Range(0,8).Select(j=>block*Bs+512*j))
                    .Where(pos=>!current.AsSpan(pos,512).SequenceEqual(after.AsSpan(pos,512))).ToArray();
                if(sectors.Length>1)
                {
                    for(int j=0;j<sectors.Length;j+=2)
                        after.AsSpan(sectors[j],512).CopyTo(current.AsSpan(sectors[j]));
                    mixed++;
                    if(stage==PublicationStage.Clean)headers++;
                    Check(stage);
                }
                current=after;
                Check(stage);
            }

            void Refuse(byte[] bytes,string why)
            {
                var digest=RecordHash(bytes);
                Reject<InvalidDataException>(()=>Publication.Recover(bytes,wire,pin),why);
                Require(RecordHash(bytes)==digest,"refusal never writes "+why);
            }
            int payload=publication.Pages(PublicationStage.Payload).First()*Bs;
            var torn=target.ToArray();
            torn[payload+17]^=1;
            Refuse(torn,"foreign data inside one sector");
            var crossed=target.ToArray();
            source.AsSpan(payload,512).CopyTo(crossed.AsSpan(payload));
            Refuse(crossed,"missing earlier sector after publication");
            var unrelated=source.ToArray();
            unrelated[^1]^=1;
            Refuse(unrelated,"outside write set");
            Refuse(source[..^Bs],"wrong image length");
            Reject<InvalidDataException>(()=>Publication.Recover(current,wire[..^1],pin),"short record");
            Reject<InvalidDataException>(()=>Publication.Recover(current,wire,RecordHash(target)),"wrong seal");
            Reject<OperationCanceledException>(()=>Publication.Recover(current,wire,pin,new(true)),"cancel recovery");
            Reject<OperationCanceledException>(()=>publication.Capture(new(true)),"cancel capture");
            void Invalid(Action<byte[]> alter)
            {
                var changed=wire.ToArray();
                alter(changed);
                string fresh=RecordHash(changed);
                Require(fresh!=pin,"test changes record");
                Reject<InvalidDataException>(()=>Publication.Recover(source,changed,pin),"record digest mismatch");
                Reject<InvalidDataException>(()=>Publication.Recover(source,changed,fresh),"invalid record content");
            }
            foreach(int n in new[]{0,8,16,24,40,56,88,120,124,200,Bs+8,Bs+8+Bs,wire.Length-1})
                Invalid(bytes=>bytes[n]^=1);
            Invalid(bytes=>WriteUInt32LittleEndian(bytes.AsSpan(Bs),0));
            Invalid(bytes=>WriteUInt32LittleEndian(bytes.AsSpan(Bs+4),1024));
            Invalid(bytes=>WriteUInt32LittleEndian(bytes.AsSpan(Bs),7));
            var held=Publication.Recover(current,wire,pin);
            current.AsSpan().Clear();
            wire.AsSpan().Clear();
            Require(RecordImage(held.Original).SequenceEqual(source) &&
                RecordImage(held.Revised).SequenceEqual(target),"no caller buffer alias");
            source=target;
        }
        Require(probes>=50 && mixed>=10 && headers>0,"exercise real sector mixtures");
        Console.WriteLine($"RECORD  {probes} restarts, {mixed} sector mixtures, {headers} torn primary headers");
        Console.WriteLine($"PASS  {count-start} independent change record checks");
    }
}

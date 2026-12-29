using System.Security.Cryptography;
using Apfs.Reader;

namespace Apfs.Tests;

internal static partial class Suite
{
    static string FixtureBinding=>Convert.ToHexString(SHA256.HashData("synthetic source and volume identity"u8));

    sealed class IndexStream:MemoryStream
    {
        internal Action? AfterRead;
        internal bool Eof;
        internal int Reads;
        public override int Read(Span<byte> buffer)
        {
            if(Eof)return 0;
            int n=base.Read(buffer[..Math.Min(buffer.Length,7)]);
            Reads++;
            AfterRead?.Invoke();
            return n;
        }
    }

    static void VerifiedIndex(byte[] bytes,string sha)
    {
        const int block=VerifiedSlice.Block;
        var source=new ProbePartition(bytes);
        using var stream=new IndexStream();
        string pin;
        static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
        using(var captured=VerifiedSlice.OpenIndexed(source,bytes.Length,stream,FixtureBinding,sha))
        {
            pin=captured.IndexSha256!;
            Require(pin==Hash(stream.ToArray()) && captured.Sha256==sha && captured.BindingSha256==FixtureBinding &&
                source.Reads==6 && source.Passes==2 && stream.Length==3*32+96,
                "fresh capture, exact external pin of serialized bytes");
            byte[] last=[9];
            captured.Read(bytes.Length-1,last);
            Require(last[0]==bytes[^1],"initial capture can serve verified bytes");
        }
        Require(stream.CanRead && source.Closes==0,"both resources are borrowed");
        byte[] good=stream.ToArray();
        Reject<IOException>(()=>VerifiedSlice.OpenIndexed(source,bytes.Length,stream,FixtureBinding),"never overwrite");
        Require(stream.ToArray().AsSpan().SequenceEqual(good),"occupied destination unchanged");

        int before=source.Reads;
        VerifiedSlice Restore()=>VerifiedSlice.Restore(source,bytes.Length,stream,
            FixtureBinding.ToLowerInvariant(),pin.ToLowerInvariant(),sha.ToLowerInvariant());
        using(var restored=Restore())
        {
            Require(restored.IndexSha256==pin && restored.Sha256==sha && source.Reads==before,
                "restore without touching partition data");
            byte[] span=new byte[block+19];
            restored.Read(block-2,span);
            Require(span.AsSpan().SequenceEqual(bytes.AsSpan(block-2)) && source.Reads==before+3,
                "three checked blocks after restore");
            // Replace both the data and its corresponding hash after the index
            // has been opened. The cached page pin must remain authoritative.
            bytes[1]^=1;
            SHA256.HashData(bytes.AsSpan(0,block),stream.GetBuffer().AsSpan(0,32));
            before=source.Reads;
            Reject<IOException>(()=>restored.Read(0,span),"coordinated index and data mutation");
            Require(!span.AsSpan().ContainsAnyExcept((byte)0) && source.Reads==before,
                "bad page stops before source I/O");
            bytes[1]^=1;
            good.CopyTo(stream.GetBuffer(),0);
            Reject<IOException>(()=>restored.Read(0,span),"restored index cannot heal the old view");
        }
        foreach(string bad in new[]{"",new string('0',64),"invalid",null!})
        {
            Reject<ArgumentException>(()=>VerifiedSlice.Restore(source,bytes.Length,stream,bad,pin),"require binding");
            Reject<ArgumentException>(()=>VerifiedSlice.Restore(source,bytes.Length,stream,FixtureBinding,bad),"require independent pin");
        }
        Reject<IOException>(()=>VerifiedSlice.Restore(source,bytes.Length,stream,sha,pin),"wrong binding");
        Reject<IOException>(()=>VerifiedSlice.Restore(source,bytes.Length,stream,FixtureBinding,sha),"raw hash alone cannot authenticate index");
        Reject<IOException>(()=>VerifiedSlice.Restore(source,bytes.Length,stream,FixtureBinding,pin,pin),"wrong expected source SHA");
        foreach(int at in new[]{0,95,96,104,112,116,120,128,160})
        {
            byte[] altered=good.ToArray();
            altered[at]^=1;
            using var bad=new MemoryStream(altered,false);
            Reject<IOException>(()=>VerifiedSlice.Restore(source,bytes.Length,bad,FixtureBinding,pin),"modified index");
            if(at is >=96 and <128 or 160)
                Reject<IOException>(()=>VerifiedSlice.Restore(source,bytes.Length,bad,FixtureBinding,Hash(altered)),
                    "malformed metadata rejected even with matching stream hash");
        }
        foreach(int n in new[]{0,32,good.Length-1,good.Length+1})
        {
            using var resized=new MemoryStream(new byte[n]);
            Reject<IOException>(()=>VerifiedSlice.Restore(source,bytes.Length,resized,FixtureBinding,pin),"wrong size");
        }
        stream.Eof=true;
        Reject<IOException>(()=>Restore(),"short read despite reported length");
        stream.Eof=false;
        using(var stop=new CancellationTokenSource())
        {
            stream.AfterRead=stop.Cancel;
            Reject<OperationCanceledException>(()=>VerifiedSlice.Restore(source,bytes.Length,stream,FixtureBinding,pin,
                cancel:stop.Token),"stop during fragmented read");
            stream.AfterRead=null;
        }
        Require(source.Reads==before,"untrusted and cancelled restore never touch partition");
        using(var restored=Restore())
        {
            stream.SetLength(good.Length-1);
            byte[] target=[1,2];
            Reject<IOException>(()=>restored.Read(1,target),"truncated open stream");
            Require(target is [0,0] && source.Reads==before,"truncation clears output");
        }
        // A forged write or a source alteration between passes must never
        // yield a view with an exportable pin, even when the length is right.
        using(var tampered=new IndexStream())
        {
            source.After=()=>{if(source.Reads==before+4)tampered.GetBuffer()[0]^=1;};
            Reject<IOException>(()=>VerifiedSlice.OpenIndexed(source,bytes.Length,tampered,FixtureBinding),
                "final serialized bytes differ from first-pass pins");
            source.After=null;
        }
        using(var partial=new IndexStream())
        using(var stop=new CancellationTokenSource())
        {
            source.After=stop.Cancel;
            Reject<OperationCanceledException>(()=>VerifiedSlice.OpenIndexed(source,bytes.Length,partial,FixtureBinding,
                cancel:stop.Token),"cancel streaming capture");
            source.After=null;
            Require(partial.Length==0 && source.Closes==0,"no receipt or caller resource disposal");
        }
        Console.WriteLine("PASS  streamed capture, externally pinned restore, binding, malformed index, truncation and page substitution");
    }
}

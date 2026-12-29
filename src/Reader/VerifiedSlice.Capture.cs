using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using Apfs.Core;

namespace Apfs.Reader;

internal sealed partial class VerifiedSlice
{
    // One additional block only during the first full read. All source and
    // index operations stay on the calling thread. In particular, the second
    // pass still verifies each block BEFORE starting another read.
    void CaptureBlocks(byte[] primary,IncrementalHash first,PartitionIndex output,
        CancellationToken cancel,IProgress<ScanProgress>? progress,string step)
    {
        var extra=ArrayPool<byte>.Shared.Rent(Block);
        try
        {
            using var hashes=new BlockHasher(first);
            var buffer=primary;
            int pending=-1;
            void Commit()
            {
                if(pending<0)return;
                var pin=hashes.Finish();
                Check(cancel);
                output.Append(pending,pin);
                Check(cancel);
                pending=-1;
            }
            for(long at=0;at<Length;)
            {
                Check(cancel);
                int count=(int)Math.Min(Block,Length-at);
                var bytes=buffer.AsSpan(0,count);
                bytes.Fill(0x55);
                source.Read(at,bytes);
                Check(cancel);
                Commit();
                pending=checked((int)(at/Block)*Digest);
                hashes.Start(buffer,count);
                buffer=ReferenceEquals(buffer,primary)?extra:primary;
                at+=count;
                // Drain on progress boundaries (also every full index page).
                // A canceled callback must not trigger another source read.
                if(at==Length || at%(16<<20)==0)
                {
                    Commit();
                    progress?.Report(new(step,at,Length){PartitionStage=PartitionScanStage.FirstRead});
                }
            }
            Check(cancel);
        }
        finally{ArrayPool<byte>.Shared.Return(extra,true);}
    }

    // Single producer, one immutable block in flight. No task or wait handle
    // per MiB. Dispose joins before either pooled buffer or the full hash
    // can be released, including on I/O error and mid-read cancellation.
    sealed class BlockHasher:IDisposable
    {
        readonly IncrementalHash full;
        readonly byte[] pin=new byte[Digest];
        readonly object sync=new();
        readonly Thread worker;
        byte[]? input;
        int length;
        bool stopping,claimed;
        ExceptionDispatchInfo? failed;

        internal BlockHasher(IncrementalHash full)
        {
            this.full=full;
            worker=new Thread(Run){IsBackground=true,Name="APFS partition checksum"};
            worker.Start();
        }

        // If the next read completes while the ordered hash is still busy,
        // let the reader compute the block digest instead of waiting idle.
        // Both readers only inspect the immutable submitted block. The
        // producer cannot reuse it before Finish has joined both operations.
        void HashBlock()
        {
            byte[] data;
            int used;
            lock(sync)
            {
                if(input==null || claimed)return;
                claimed=true;
                data=input;
                used=length;
            }
            SHA256.HashData(data.AsSpan(0,used),pin);
        }

        void Run()
        {
            try
            {
                while(true)
                {
                    byte[] data;
                    int used;
                    lock(sync)
                    {
                        while(!stopping && input==null)Monitor.Wait(sync);
                        if(stopping)return;
                        data=input!;
                        used=length;
                    }
                    full.AppendData(data,0,used);
                    HashBlock();
                    lock(sync)
                    {
                        input=null;
                        Monitor.Pulse(sync);
                    }
                }
            }
            catch(Exception error)
            {
                lock(sync)
                {
                    failed=ExceptionDispatchInfo.Capture(error);
                    input=null;
                    Monitor.Pulse(sync);
                }
            }
        }

        internal void Start(byte[] data,int count)
        {
            lock(sync)
            {
                failed?.Throw();
                if(stopping || input!=null)throw new InvalidOperationException();
                claimed=false;
                input=data;
                length=count;
                Monitor.Pulse(sync);
            }
        }

        internal ReadOnlySpan<byte> Finish()
        {
            HashBlock();
            lock(sync)
            {
                while(input!=null)Monitor.Wait(sync);
                failed?.Throw();
                return pin;
            }
        }

        public void Dispose()
        {
            lock(sync)
            {
                stopping=true;
                Monitor.Pulse(sync);
            }
            worker.Join();
            Array.Clear(pin);
        }
    }
}

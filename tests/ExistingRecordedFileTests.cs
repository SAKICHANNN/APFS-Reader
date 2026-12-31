using Apfs.Core;
using Microsoft.Win32.SafeHandles;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;
using Stage=Apfs.Reader.Transactions.PublicationStage;

namespace Apfs.Tests;

internal static partial class Suite
{
    static partial class CycleCases
    {
        // No existing file can be a writable target. Pin the checkout path
        // and create the directory and all three handles exclusively here.
        static InputPath RecordedDirectory()
        {
            string project=Environment.CurrentDirectory;
            Require(DriverLabLocation.Allowed(project,dedicated:true) &&
                new DriveInfo(project[..3]).AvailableFreeSpace>256L<<20,"offline file test headroom");
            using var scratch=new InputPath(Path.Combine(project,"artifacts","scratch"));
            string name=Path.Combine(scratch.Folder,"recorded-"+Guid.NewGuid().ToString("N"));
            if(!CreateCycleDirectory(name,0))throw new IOException("New directory required.");
            return new InputPath(name);
        }

        static SafeFileHandle CreateRecorded(InputPath folder,string leaf)
        {
            WindowsInput.CheckPart(leaf);
            return File.OpenHandle(Path.Combine(folder.Folder,leaf),FileMode.CreateNew,
                FileAccess.ReadWrite,FileShare.None,FileOptions.WriteThrough);
        }

        sealed class FileChangeStore(SafeFileHandle file):Publication.IChangeStore
        {
            public long Length=>RandomAccess.GetLength(file);
            public int Append(ReadOnlySpan<byte> bytes)
            {
                Require(Length==0 && bytes.Length is >0 and <=Publication.MaxRecordBytes,"fresh change store");
                RandomAccess.Write(file,bytes,0);
                return bytes.Length;
            }
            public void Flush()=>RandomAccess.FlushToDisk(file);
            public int Read(long at,Span<byte> bytes)=>RandomAccess.Read(file,bytes,at);
        }

        static byte[] ReadRecorded(InputPath folder,string leaf,int expected)
        {
            using var file=folder.OpenFile(leaf,exact:true)!;
            Require(expected>0 && expected<=4*MiB && RandomAccess.GetLength(file)==expected,"file size "+leaf);
            var data=new byte[expected];
            for(int offset=0;offset<expected;)
            {
                int n=RandomAccess.Read(file,data.AsSpan(offset),offset);
                if(n==0)throw new EndOfStreamException();
                offset+=n;
            }
            Require(RandomAccess.GetLength(file)==expected,"stable size "+leaf);
            return data;
        }

        // Stop after a complete checkpoint, or persist one new sector
        // of the primary and report that short transfer to the writer.
        static void RecordToFile(InputPath folder,byte[] seed,Publication op,string mode,string? exit=null)
        {
            Require(mode is "complete" or "checkpoint" or "torn","fixed transfer case");
            using var file=CreateRecorded(folder,mode+".bin");
            using var record=CreateRecorded(folder,mode+".changes");
            using var pin=CreateRecorded(folder,mode+".pin");
            RandomAccess.Write(file,seed,0);
            RandomAccess.FlushToDisk(file);
            var writer=new Publication.RecordedTarget(op);
            bool cut=false;
            var barriers=new List<Stage>();
            int Read(Stage stage,long at,Span<byte> bytes)=>RandomAccess.Read(file,bytes,at);
            int Write(Stage stage,long at,ReadOnlySpan<byte> bytes)
            {
                Require(!cut && at>=0 && at<=seed.Length-bytes.Length && RandomAccess.GetLength(file)==seed.Length,
                    "write within generated file");
                if(exit=="Ready")Environment.Exit(73);
                if((exit=="PayloadSector" && stage==Stage.Payload) ||
                    (exit=="PrimarySector" && stage==Stage.Clean))
                {
                    RandomAccess.Write(file,bytes[..512],at);
                    RandomAccess.FlushToDisk(file);
                    Environment.Exit(73);
                }
                if(mode=="torn" && stage==Stage.Clean)
                {
                    Require(at==0 && bytes.Length==Bs,"one primary header");
                    RandomAccess.Write(file,bytes[..512],0);
                    RandomAccess.FlushToDisk(file);
                    cut=true;
                    return 512;
                }
                RandomAccess.Write(file,bytes,at);
                return bytes.Length;
            }
            void Flush(Stage stage)
            {
                Require(!cut,"no flush after interruption");
                RandomAccess.FlushToDisk(file);
                if(exit==stage.ToString())Environment.Exit(73);
                barriers.Add(stage);
                if(mode=="checkpoint" && stage==Stage.Checkpoint)
                {
                    cut=true;
                    throw new IOException("Injected checkpoint interruption.");
                }
            }

            Publication.TransferReceipt Apply()=>writer.Apply(RandomAccess.GetLength(file),Write,Flush,Read,
                new FileChangeStore(record),new FileChangeStore(pin));
            if(mode=="complete")
            {
                var receipt=Apply();
                Require(receipt.ImageSha256==RecordHash(op.Snapshot(Stage.Clean)) &&
                    receipt.RecordSha256==op.Capture().Sha256 && receipt.Pages==op.Transfers().Length,
                    "completed on-disk transaction");
            }
            else
            {
                Reject<IOException>(()=>Apply(),"injected file interruption");
                Require(cut,"reached the intended cut");
            }
            Require(barriers.SequenceEqual(Enum.GetValues<Stage>().Skip(1).Take(mode=="complete"?7:6)) &&
                RandomAccess.GetLength(file)==seed.Length,"durable stages and fixed size");
        }

        internal static void RecordedExit(string stop)
        {
            using var folder=RecordedDirectory();
            var (seed,op)=RecordedCase();
            // Transmit the independent anchor before the first file write.
            Console.WriteLine($"RECORDEXIT  {stop} {Path.GetFileName(folder.Folder)} {op.Capture().Sha256} "+
                $"{RecordHash(seed)} {RecordHash(op.Snapshot(Stage.Clean))}");
            Console.Out.Flush();
            // The child exits from inside the callback. No Dispose or
            // finally block in this chain can finish the transaction.
            RecordToFile(folder,seed,op,"complete",stop);
            throw new InvalidOperationException("Expected a deliberate exit.");
        }

        internal static void RecordedRead()
        {
            string project=Environment.CurrentDirectory;
            Require(DriverLabLocation.Allowed(project,dedicated:true),"offline read test");
            // Exactly one binary id and one independently supplied hash.
            // No user path or variable filename is accepted.
            using var input=Console.OpenStandardInput();
            Span<byte> request=stackalloc byte[48];
            input.ReadExactly(request);
            Require(input.ReadByte()==-1,"fixed reopen request");
            string name="recorded-"+new Guid(request[..16]).ToString("N");
            using var folder=new InputPath(Path.Combine(project,"artifacts","scratch",name));
            byte[] pin=ReadRecorded(folder,"complete.pin",32);
            Require(pin.AsSpan().SequenceEqual(request[16..]),"independent digest mismatch");
            byte[] record=ReadRecorded(folder,"complete.changes",Bs+160*(8+2*Bs));
            byte[] image=ReadRecorded(folder,"complete.bin",4*MiB);
            var result=Publication.Recover(image,record,Convert.ToHexString(pin));
            Console.WriteLine($"REOPENED  {RecordHash(image)} {RecordHash(RecordImage(result.Original))} "+
                $"{RecordHash(RecordImage(result.Revised))} {result.AtOriginal} {result.AtRevised}");
        }

        internal static void RecordedFiles()
        {
            int start=count;
            using var folder=RecordedDirectory();
            var (seed,op)=RecordedCase();
            byte[] final=op.Snapshot(Stage.Clean);
            var saved=op.Capture();
            var hashes=new List<string>();
            foreach(string mode in new[]{"complete","checkpoint","torn"})
            {
                RecordToFile(folder,seed,op,mode);
                // All writable handles have closed. Use only the reopened
                // observation and the two persisted records to reconstruct.
                byte[] seen=ReadRecorded(folder,mode+".bin",seed.Length);
                byte[] record=ReadRecorded(folder,mode+".changes",saved.Bytes.Length);
                byte[] pin=ReadRecorded(folder,mode+".pin",32);
                string external=Convert.ToHexString(pin);
                Require(external==saved.Sha256 && record.SequenceEqual(saved.Bytes),"unchanged persistent record");
                var pair=Publication.Recover(seen,record,external);
                var before=RecordImage(pair.Original);
                var after=RecordImage(pair.Revised);
                Require(before.SequenceEqual(seed) && after.SequenceEqual(final) && !pair.AtOriginal &&
                    pair.AtRevised==(mode=="complete"),"both exact endpoints on reopen "+mode);
                var expected=op.Snapshot(mode=="complete"?Stage.Clean:Stage.Checkpoint);
                if(mode=="torn")
                {
                    final.AsSpan(0,512).CopyTo(expected);
                    Require(!seen.AsSpan(0,Bs).SequenceEqual(seed.AsSpan(0,Bs)) &&
                        !seen.AsSpan(0,Bs).SequenceEqual(final.AsSpan(0,Bs)),"genuinely torn primary");
                    WriteSeed(Path.Combine(folder.Folder,"original.apfs"),before);
                    WriteSeed(Path.Combine(folder.Folder,"revised.apfs"),after);
                }
                Require(seen.SequenceEqual(expected),"exact persisted cut "+mode);
                hashes.AddRange([RecordHash(seen),RecordHash(record),RecordHash(pin)]);
            }
            foreach(string name in new[]{"original.apfs","revised.apfs"})
                hashes.Add(RecordHash(ReadRecorded(folder,name,seed.Length)));
            Console.WriteLine($"RECORDFILE  {Path.GetFileName(folder.Folder)} {string.Join(' ',hashes)}");
            Console.WriteLine($"PASS  {count-start} recorded file checks");
        }
    }

    public static void ExistingRecordedExit(string stop)=>CycleCases.RecordedExit(stop);
    public static void ExistingRecordedRead()=>CycleCases.RecordedRead();
    public static void ExistingRecordedFiles()=>CycleCases.RecordedFiles();
}

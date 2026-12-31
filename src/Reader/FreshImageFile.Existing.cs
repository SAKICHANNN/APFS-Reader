using System.Security.Cryptography;
using Apfs.Core;
using Apfs.Mount;
using Apfs.Reader.Transactions;
using Publication=Apfs.Reader.Transactions.ExistingVolume.Revision.Publication;

namespace Apfs.Reader;

internal sealed partial class FreshImageFile
{
    internal bool CanTrackCopy(WorkspaceFileGuard owner,ExistingVolume.CopyLayout plan)=>
        Monitor.IsEntered(gate) && ReferenceEquals(guard,owner) && ReferenceEquals(copy,plan) &&
        stage==Stage.Revising && inspected && hash==plan.Digest && written==plan.Length;

    // Only a new, exclusive staging file can receive a publication. The
    // original image stays pinned read-only for the entire session.
    // Neither file nor an arbitrary writer escapes this owner.
    internal sealed class ExistingStage:IDisposable
    {
        readonly ImageSource original;
        readonly FreshImageFile file;
        readonly Publication.Target target;
        readonly string destination;
        ExistingVolume.CopyLayout.Growth? growth;
        internal long ReservedGrowth=>growth?.Reserved??0;
        internal ExistingVolume.SourceBinding Binding {get;}
        internal NativeDiskLayout? Disk=>file.layout;
        internal string PartialPath=>file.PartialPath;
        enum Phase { Open,Transfer,Drain,Ready }
        Phase phase;
        PublicationStage barrier;
        bool wrotePrimary;
        long transferred;
        internal long Transferred{get{lock(file.gate)return transferred;}}

        internal ExistingStage(string image,string destination,CancellationToken cancel=default,Session? owner=null,
            NativeVolumes.PreparationMeter? meter=null,CopySource? prepared=null)
        {
            cancel.ThrowIfCancellationRequested();
            this.destination=destination;
            using var seed=prepared??new CopySource(image,destination,cancel,owner,meter);
            original=seed.Take(image,destination,owner);
            try
            {
                Binding=seed.Binding;
                var source=Binding.Source;
                CheckInput();
                if(Binding.SourceDisk is {} originalDisk)
                {
                    var disk=NativeImages.NewDiskLayout(originalDisk,source);
                    file=Binding.Layout is {} copy?CreateDiskCopy(destination,disk,copy):CreatePartition(destination,disk);
                }
                else file=Binding.Layout is {} plan?CreateCopy(destination,plan):Create(destination,source.Length);
                try
                {
                    Seed(source,cancel,meter);
                    target=new(source,file.length,Write,Flush,Read,cancel,
                        meter?.Track(NativePreparationStep.ComparingImage));
                    CheckInput();
                }
                catch{file.Dispose();throw;}
            }
            catch{original.Dispose();throw;}
        }

        void CheckInput()
        {
            Binding.Confirm();
            if(!original.SameFile)throw new IOException("The original image changed.");
        }

        void Seed(ExistingVolume source,CancellationToken cancel,NativeVolumes.PreparationMeter? meter)
        {
            var buffer=new byte[file.copy==null?MiB:ExistingVolume.CopyLayout.Unit];
            try
            {
                meter?.Report(NativePreparationStep.WritingImage,0,source.Length);
                for(long at=0;at<source.Length;at+=buffer.Length)
                {
                    cancel.ThrowIfCancellationRequested();
                    var data=buffer.AsSpan(0,(int)Math.Min(buffer.Length,source.Length-at));
                    source.CopyTo(at,data);
                    file.Append(data);
                    meter?.Report(NativePreparationStep.WritingImage,at+data.Length,source.Length);
                }
            }
            finally{Array.Clear(buffer);}
            using(var view=file.Seal(cancel,meter?.Readback()))
            {
                CheckRevision(file.Sha256==Binding.Sha256);
                _=NativeImages.InspectRevision(view,source,destination,file.Sha256,Binding.Sha256,null,cancel);
            }
            lock(file.gate)
            {
                file.Require(Stage.Sealed);
                CheckRevision(file.inspected);
                file.stage=Stage.Revising;
                if(file.copy!=null)growth=file.guard.TrackCopy(file);
                file.inspected=false;
                file.hash=null;
                file.current=null;
            }
        }

        int Read(PublicationStage part,long at,Span<byte> bytes)
        {
            file.Require(Stage.Revising);
            var stream=file.guard.Stream;
            CheckRevision(stream.Length==file.StoredBytes && bytes.Length>0);
            stream.Position=file.Position(at,bytes.Length);
            stream.ReadExactly(bytes);
            return bytes.Length;
        }

        void Expect(PublicationStage part)
        {
            file.Require(Stage.Revising);
            CheckRevision(file.guard.Stream.Length==file.StoredBytes && (phase switch
            {
                Phase.Transfer=>part is >=PublicationStage.Retired and <=PublicationStage.Checkpoint &&
                    (int)part==(int)barrier+1,
                Phase.Drain=>part==PublicationStage.Clean && barrier==PublicationStage.Checkpoint,
                _=>false
            }));
        }

        int Write(PublicationStage part,long at,ReadOnlySpan<byte> bytes)
        {
            Expect(part);
            const int window=Publication.Target.Window;
            CheckRevision(at>=0 && at%PageBytes==0 && bytes.Length>0 && bytes.Length%PageBytes==0 &&
                (part==PublicationStage.Payload?at%window+bytes.Length<=window:bytes.Length==PageBytes) &&
                (part==PublicationStage.Clean)==(at==0) && !wrotePrimary);
            // A group fits within one allocation band. Check each planned
            // address before issuing I/O or leaving a verified hole intact.
            if(part!=PublicationStage.Clean && growth!=null)
            {
                bool store=growth.Accept(part,at,bytes[..PageBytes]);
                for(int i=PageBytes;i<bytes.Length;i+=PageBytes)
                    CheckRevision(growth.Accept(part,at+i,bytes.Slice(i,PageBytes))==store);
                if(!store)return bytes.Length;
            }
            var stream=file.guard.Stream;
            long position=file.Position(at,bytes.Length);
            stream.Position=position;
            stream.Write(bytes);
            CheckRevision(stream.Position==position+bytes.Length && stream.Length==file.StoredBytes);
            wrotePrimary=at==0;
            transferred=checked(transferred+bytes.Length);
            return bytes.Length;
        }

        void Flush(PublicationStage part)
        {
            Expect(part);
            CheckRevision(part!=PublicationStage.Clean || wrotePrimary);
            file.guard.Stream.Flush(true);
            file.CheckStage();
            CheckInput();
            barrier=part;
        }

        void Run(Action work,CancellationToken cancel)
        {
            lock(file.gate)
            {
                try
                {
                    file.Require(Stage.Revising);
                    cancel.ThrowIfCancellationRequested();
                    CheckRevision(phase==Phase.Open);
                    CheckInput();
                    file.CheckStage();
                    work();
                    CheckInput();
                    file.CheckStage();
                    cancel.ThrowIfCancellationRequested();
                }
                catch{file.Fail();throw;}
            }
        }

        internal void Advance(Publication change,CancellationToken cancel=default)
            =>Run(()=>
            {
                growth?.Begin(change,file.guard.AvailableBytes(),cancel);
                phase=Phase.Transfer;
                barrier=PublicationStage.Blank;
                target.Advance(change,cancel);
                CheckRevision(barrier==PublicationStage.Checkpoint);
                growth?.Complete(change);
                phase=Phase.Open;
            },cancel);

        internal void Inspect(ExistingVolume expected,CancellationToken cancel=default)
            =>Run(()=>target.Inspect(expected,cancel),cancel);

        internal void Finish(ExistingVolume expected,CancellationToken cancel=default)
            =>Run(()=>
            {
                phase=Phase.Drain;
                target.Finish(expected,cancel);
                CheckRevision(transferred==0 || wrotePrimary && barrier==PublicationStage.Clean);
                phase=Phase.Ready;
            },cancel);

        internal sealed record Digests(string Partition,string? Disk);

        internal Digests Measure(ExistingVolume expected,CancellationToken cancel)
        {
            lock(file.gate)
            {
                file.Require(Stage.Revising);
                CheckRevision(phase==Phase.Ready && expected.Length==file.length);
                if(file.envelope==null)return new(expected.DigestWithCancellation(cancel),null);
                var (disk,partition,_)=expected.DiskDigests(file.envelope,cancel,null);
                return new(partition,disk);
            }
        }

        internal sealed record Journal(WorkspaceTree Tree,FileStream Stream,WorkspaceReceipt Receipt,Digests Output)
        {
            internal void Verify(ExistingVolume.SourceBinding binding,CancellationToken cancel)
            {
                CheckRevision(ReferenceEquals(binding.Dispatch,Tree.Catalog) &&
                    Tree.PublicationDrained(Receipt.Generation) && Receipt.SourceId==binding.Identity);
                var log=Tree.CommittedLog;
                CheckRevision(log.Fingerprint==Receipt.Sha256 &&
                    WorkspaceReceipt.Capture(log,Stream,binding.Identity,Receipt.Sha256,cancel)==Receipt &&
                    Tree.PublicationDrained(Receipt.Generation));
                Tree.Catalog.Verify(true,cancel);
            }
        }

        // Drain and release are separate. A later workspace or dispatcher
        // failure may still discard this attempt without assigning a name.
        internal ImageResult Commit(ExistingVolume expected,CancellationToken cancel=default,Journal? journal=null)
        {
            lock(file.gate)
            {
                try
                {
                    file.Require(Stage.Revising);
                    cancel.ThrowIfCancellationRequested();
                    CheckRevision(phase==Phase.Ready);
                    file.CheckStage();
                    CheckInput();
                    journal?.Verify(Binding,cancel);
                    target.VerifyFinished(expected,cancel);
                    var planned=Measure(expected,cancel);
                    CheckRevision(journal==null || journal.Output==planned);
                    string digest=planned.Partition;
                    file.stage=Stage.Sealed;
                    file.hash=digest;
                    ImageResult result;
                    using(var saved=file.current=new Reader(file))
                    {
                        // FinalDiskDigest verifies both ranges together for a GPT output.
                        if(planned.Disk==null)CheckDigest(saved,digest,cancel);
                        result=NativeImages.InspectRevision(saved,expected,destination,digest,
                            Binding.Sha256,journal?.Receipt,cancel);
                    }
                    if(planned.Disk is {} whole)
                    {
                        CheckRevision(file.FinalDiskDigest(cancel)==whole);
                        result=result with {Bytes=file.StoredBytes,Sha256=whole,SourceSha256=Binding.StoredSha256};
                    }
                    var source=ImageVerification.Run(original,cancel,null);
                    CheckRevision(source.StoredBytes==Binding.StoredBytes &&
                        source.StoredSha256.Equals(Binding.StoredSha256,StringComparison.OrdinalIgnoreCase));
                    journal?.Verify(Binding,cancel);
                    file.Require(Stage.Sealed);
                    CheckInput();
                    file.Commit(cancel);
                    return result;
                }
                catch{file.Fail();throw;}
            }
        }

        static void CheckDigest(ISource saved,string digest,CancellationToken cancel)
        {
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer=new byte[MiB];
            try
            {
                for(long at=0;at<saved.Length;at+=MiB)
                {
                    cancel.ThrowIfCancellationRequested();
                    var bytes=buffer.AsSpan(0,(int)Math.Min(MiB,saved.Length-at));
                    saved.Read(at,bytes);
                    hash.AppendData(bytes);
                }
                CheckRevision(Matches(digest,hash.GetHashAndReset()));
            }
            finally{Array.Clear(buffer);}
        }

        internal void Abort()
        {
            lock(file.gate)file.Fail();
        }

        public void Dispose()
        {
            lock(file.gate)
            {
                try{file.Dispose();}
                finally{original.Dispose();}
            }
        }
    }
}

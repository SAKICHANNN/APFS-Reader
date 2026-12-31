using Apfs.Core;
using Apfs.Reader.Transactions;

namespace Apfs.Reader;

internal sealed partial class FreshImageFile
{
    // Reopen the requested regular file read-only. Keep this exact handle
    // through the space check and pass it to one staging owner, or close
    // it here if preparation stops before the transfer.
    internal sealed class CopySource:IDisposable
    {
        readonly string input,output;
        readonly Session? owner;
        ImageSource? held;
        internal ExistingVolume.SourceBinding Binding {get;}
        internal long SeedBytes=>Binding.Layout?.RequiredBytes??Binding.Source.Length;

        internal CopySource(string image,string destination,CancellationToken cancel=default,Session? session=null,
            NativeVolumes.PreparationMeter? meter=null)
        {
            cancel.ThrowIfCancellationRequested();
            WorkspaceFileGuard.CheckImagePath(image);
            WorkspaceFileGuard.CheckImagePath(destination);
            if(image.Equals(destination,StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a new file for the edited copy.");
            input=image;
            output=destination;
            owner=session;
            var file=new ImageSource(image,cancel);
            try
            {
                var source=ExistingVolume.BorrowRevision(file,cancel);
                NativeImages.RequireLabel(source.Volume.Name);
                var check=meter?.Track(NativePreparationStep.CheckingWorkspace);
                Binding=session==null?new(source,cancel,check,planCopy:true):
                    new(source,session,file.PathName,cancel,check);
                Binding.Confirm();
                cancel.ThrowIfCancellationRequested();
                if(!file.SameFile)throw new IOException("The original image changed.");
                held=file;
            }
            catch{file.Dispose();throw;}
        }

        internal ImageSource Take(string image,string destination,Session? session)
        {
            if(input!=image || output!=destination || !ReferenceEquals(session,owner))
                throw new InvalidDataException("The checked source belongs to a different copy.");
            return Interlocked.Exchange(ref held,null)??throw new InvalidOperationException("Source no longer held.");
        }

        public void Dispose()=>Interlocked.Exchange(ref held,null)?.Dispose();
    }
}

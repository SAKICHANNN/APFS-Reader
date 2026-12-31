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
        internal long SeedBytes=>Binding.SeedBytes;
        internal NativeDiskLayout? DestinationDisk {get;}

        internal CopySource(string image,string destination,CancellationToken cancel=default,Session? session=null,
            NativeVolumes.PreparationMeter? meter=null,NativeDiskLayout? destinationDisk=null)
        {
            cancel.ThrowIfCancellationRequested();
            bool disk=image.EndsWith(".img",StringComparison.OrdinalIgnoreCase);
            if(!disk && destinationDisk!=null)
                throw new InvalidDataException("A flat source requires a flat copy.");
            if(disk)
            {
                WorkspaceFileGuard.CheckDiskPath(image);
                WorkspaceFileGuard.CheckDiskPath(destination);
            }
            else
            {
                WorkspaceFileGuard.CheckImagePath(image);
                WorkspaceFileGuard.CheckImagePath(destination);
            }
            if(image.Equals(destination,StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose a new file for the edited copy.");
            input=image;
            output=destination;
            owner=session;
            var file=new ImageSource(image,cancel);
            try
            {
                var check=meter?.Track(NativePreparationStep.CheckingWorkspace);
                if(disk)Binding=new(file,session,cancel,check);
                else
                {
                    var source=ExistingVolume.BorrowFlat(file,cancel);
                    Binding=session==null?new(source,cancel,check,planCopy:true):
                        new(source,session,file.PathName,cancel,check);
                }
                NativeImages.RequireLabel(Binding.Source.Volume.Name);
                if(Binding.SourceDisk is {} original)
                    DestinationDisk=NativeImages.NewDiskLayout(original,Binding.Source,destinationDisk);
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

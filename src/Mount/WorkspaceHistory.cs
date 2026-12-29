namespace Apfs.Mount;

internal sealed partial class WorkspaceLog
{
    // A window borrows the original read-only stream and its positioning
    // lock. Its logical end is selected by a verified chain traversal, never
    // by an offset supplied by a caller. It cannot own or extend that file.
    sealed record HistoryWindow(WorkspaceLog Source,long Bytes)
    {
        internal void Check(FileStream stream,bool create,bool borrowed)
        {
            if(create || !borrowed || stream.CanWrite || Source.borrowed || !Source.Owns(stream) ||
                Source.RecoveredTailBytes!=0 || Bytes<3*Page || Bytes%Page!=0 || Bytes>=Source.length)
                throw new InvalidDataException("An intact read-only workspace and an earlier commit are required.");
            Source.Ready();
        }
    }
    sealed record Boundary(long Bytes,byte[] Digest);
    sealed class Locate(long number)
    {
        internal readonly long Number=number;
        internal Boundary? Found;
    }

    readonly HistoryWindow? window;
    bool LengthMatches=>window==null?file.Length==length:
        !window.Source.FailureObserved && file.Length==window.Source.length && length==window.Bytes;

    internal bool IsEarlierViewOf(WorkspaceLog source)=>window!=null && ReferenceEquals(window.Source,source);

    internal WorkspaceLog Earlier(long number,CancellationToken cancel=default)
    {
        lock(gate)
        {
            cancel.ThrowIfCancellationRequested();
            Ready();
            if(borrowed || file.CanWrite || RecoveredTailBytes!=0 || generation!=initialGeneration)
                throw new InvalidOperationException("Close the drive and use an intact read-only workspace.");
            if(number<1 || number>=generation)throw new ArgumentOutOfRangeException(nameof(number));
            var locate=new Locate(number);
            Recheck(cancel,null,locate);
            var boundary=locate.Found??throw new InvalidDataException("The selected version is missing.");
            var prefix=new HistoryWindow(this,boundary.Bytes);
            var prior=new WorkspaceLog(file,SourceIdentity,false,true,cancel,window:prefix);
            try
            {
                cancel.ThrowIfCancellationRequested();
                prior.Ready();
                if(prior.generation!=number || prior.RecoveredTailBytes!=0 ||
                    !prior.lastDigest.AsSpan().SequenceEqual(boundary.Digest))
                    throw new InvalidDataException("The selected version changed while opening it.");
                return prior;
            }
            catch{prior.Dispose();throw;}
        }
    }
}

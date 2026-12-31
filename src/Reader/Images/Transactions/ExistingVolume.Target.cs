using Apfs.Core;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        internal sealed partial class Publication
        {
            // One private, already seeded copy. A failed operation permanently
            // retires the target, even if a callback swallowed a nested failure.
            // Block zero continues to locate the ring until the final drain.
            internal sealed partial class Target
            {
                internal const int Window=1<<20;
                readonly byte[] opening;
                readonly ChunkWrite write;
                readonly Action<PublicationStage> flush;
                readonly ChunkRead read;
                ExistingVolume current;
                int state,cursor;
                bool finished;

                internal Target(ExistingVolume source,long length,ChunkWrite write,
                    Action<PublicationStage> flush,ChunkRead read,CancellationToken cancel=default,
                    Action<long,long>? openingProgress=null)
                {
                    cancel.ThrowIfCancellationRequested();
                    Need(length==source.Length && RevisionSize(length),"staging length");
                    ArgumentNullException.ThrowIfNull(write);
                    ArgumentNullException.ThrowIfNull(flush);
                    ArgumentNullException.ThrowIfNull(read);
                    this.write=write;
                    this.flush=flush;
                    this.read=read;
                    current=source;
                    opening=source.Page(0).ToArray();
                    Run(source,false,cancel,()=>InspectBytes(source,false,cancel,progress:openingProgress));
                }

                void Ready(CancellationToken cancel)
                {
                    cancel.ThrowIfCancellationRequested();
                    Need(Volatile.Read(ref state)==1,"inactive staging target");
                }

                void Run(ExistingVolume before,bool clean,CancellationToken cancel,Action work)
                {
                    try
                    {
                        Need(Interlocked.CompareExchange(ref state,1,0)==0 &&
                            finished==clean && ReferenceEquals(current,before),"stale or busy target");
                        Ready(cancel);
                        work();
                        Ready(cancel);
                        Need(Interlocked.CompareExchange(ref state,0,1)==1,"interrupted target");
                    }
                    catch{Interlocked.Exchange(ref state,-1);throw;}
                }

                void Compare(PublicationStage stage,long offset,ReadOnlySpan<byte> expected,
                    Span<byte> actual,CancellationToken cancel)
                {
                    Ready(cancel);
                    ChunkVerify.PrepareReadback(expected,actual);
                    if(read(stage,offset,actual)!=actual.Length)
                        throw new EndOfStreamException($"Short {stage} read at {offset}.");
                    Ready(cancel);
                    Need(actual.SequenceEqual(expected),$"unexpected {stage} bytes at {offset}");
                }

                void Put(PublicationStage stage,int block,ReadOnlySpan<byte> previous,
                    ReadOnlySpan<byte> bytes,Span<byte> scratch,CancellationToken cancel)
                {
                    long offset=(long)block*B;
                    Need((stage==PublicationStage.Clean)==(block==0) && block>=0 &&
                        bytes.Length>0 && bytes.Length%B==0 && previous.Length==bytes.Length &&
                        block<=current.BlockCount-bytes.Length/B && (stage==PublicationStage.Payload?
                            offset%Window+bytes.Length<=Window:bytes.Length==B),"write bounds");
                    Compare(stage,offset,previous,scratch,cancel);
                    if(write(stage,offset,bytes)!=bytes.Length)
                        throw new IOException($"Short {stage} write at {offset}.");
                    Ready(cancel);
                }

                void Sync(PublicationStage stage,CancellationToken cancel)
                {
                    Ready(cancel);
                    flush(stage);
                    Ready(cancel);
                }

                internal void Advance(Publication next,CancellationToken cancel=default)
                {
                    var plan=next.plan;
                    using var both=plan.cancel.CanBeCanceled && plan.cancel!=cancel
                        ?CancellationTokenSource.CreateLinkedTokenSource(cancel,plan.cancel):null;
                    var work=both?.Token??cancel;
                    Run(plan.source,false,work,()=>
                    {
                        var windows=ActiveWindows(next,work);
                        InspectBytes(current,false,work,windows);
                        int index=0;
                        var scratch=new byte[B];
                        var zero=new byte[B];
                        for(var stage=PublicationStage.Retired;stage<=PublicationStage.Checkpoint;stage++)
                        {
                            if(stage==PublicationStage.Payload)
                            {
                                index=TransferPayload(plan,index,work);
                                continue;
                            }
                            int start=index;
                            while(index<plan.writes.Count && plan.writes[index].Stage==stage)
                            {
                                var (_,at,data)=plan.writes[index++];
                                // The same slot can first be retired, then reused.
                                bool cleared=stage!=PublicationStage.Retired && current.retired.Contains(at);
                                Put(stage,at,cleared?zero:current.Page(at),data.Bytes,scratch,work);
                            }
                            Sync(stage,work);
                            for(int i=start;i<index;i++)
                            {
                                var (_,at,data)=plan.writes[i];
                                Compare(stage,(long)at*B,data.Bytes,scratch,work);
                            }
                        }
                        Need(index==plan.writes.Count-1 && plan.writes[index].At==0 &&
                            plan.writes[index].Stage==PublicationStage.Clean,"missing primary");
                        InspectBytes(next.Verified,false,work,windows);
                        current=next.Verified;
                    });
                }

                internal void Inspect(ExistingVolume expected,CancellationToken cancel=default)
                    =>Run(expected,false,cancel,()=>InspectBytes(expected,false,cancel,ActiveWindows(null,cancel)));

                internal void Finish(ExistingVolume expected,CancellationToken cancel=default,
                    Action<long,ReadOnlySpan<byte>>? measure=null)
                    =>Run(expected,false,cancel,()=>
                    {
                        InspectBytes(expected,false,cancel);
                        if(!opening.AsSpan().SequenceEqual(expected.Page(0)))
                        {
                            var scratch=new byte[B];
                            Put(PublicationStage.Clean,0,opening,expected.Page(0),scratch,cancel);
                            Sync(PublicationStage.Clean,cancel);
                            Compare(PublicationStage.Clean,0,expected.Page(0),scratch,cancel);
                        }
                        InspectBytes(expected,true,cancel,measure:measure);
                        finished=true;
                    });

                internal void VerifyFinished(ExistingVolume expected,CancellationToken cancel=default,
                    Action<long,ReadOnlySpan<byte>>? measure=null)
                    =>Run(expected,true,cancel,()=>InspectBytes(expected,true,cancel,measure:measure));

                // Only the active session can skip wholly free windows. Check
                // all current, historical, deferred, reserved and proposed pages
                // on both sides of an edit. Revisit one more unused window each
                // time. Opening, drain and release always read every byte.
                bool[]? ActiveWindows(Publication? next,CancellationToken cancel)
                {
                    const int pages=Window/B;
                    int count=(current.BlockCount+pages-1)/pages;
                    if(count<=16)return null;
                    var selected=new bool[count];
                    selected[0]=selected[^1]=true;
                    void Include(ExistingVolume? model)
                    {
                        if(model==null)return;
                        Need(current.Length==model.Length,"window capacity");
                        var held=model.allocation.Held;
                        for(int i=0;i<count;i++)
                        {
                            Ready(cancel);
                            int first=i*pages;
                            if(!selected[i])selected[i]=first<model.ReservedPages ||
                                held.AsSpan(first,Math.Min(pages,held.Length-first)).Contains(true);
                        }
                    }
                    Include(current);
                    Include(current.prior);
                    if(next!=null)
                    {
                        Include(next.Verified);
                        Include(next.Verified.prior);
                        foreach(var write in next.plan.writes)selected[write.At/pages]=true;
                    }
                    for(int n=0;n<count-2;n++)
                    {
                        cursor=1+cursor%(count-2);
                        if(selected[cursor])continue;
                        selected[cursor]=true;
                        break;
                    }
                    return selected;
                }

                // Discover the checkpoint through the actual bytes, including
                // the opening primary. The parser also checks every requested
                // range, independently of which windows were selected.
                void InspectBytes(ExistingVolume expected,bool clean,CancellationToken cancel,bool[]? windows=null,
                    Action<long,long>? progress=null,Action<long,ReadOnlySpan<byte>>? measure=null)
                {
                    Need(measure==null || clean && windows==null,"partial digest pass");
                    using var file=new Readback(this,expected,clean,cancel);
                    var bytes=new byte[Window];
                    try
                    {
                        for(long at=0;at<file.Length;at+=Window)
                        {
                            if(at%(16L<<20)==0)progress?.Invoke(at,file.Length);
                            if(windows==null || windows[at/Window])
                                file.ReadWindow(at,bytes.AsSpan(0,(int)Math.Min(Window,file.Length-at)),measure);
                        }
                    }
                    finally{Array.Clear(bytes);}
                    var box=new Container(file,cancel);
                    Need(box.Log.IsEmpty && box.Latest.Xid==expected.Checkpoint.Xid &&
                        box.Latest.Block==expected.Checkpoint.Block,"checkpoint readback");
                    var view=box.Inspect(box.Latest,cancel);
                    Need(view.Log.IsEmpty && view.Volumes.Count==1 &&
                        view.Volumes[0].Uuid==expected.Volume.Uuid,"volume readback");
                    var tree=view.Read(view.Volumes[0],cancel);
                    var space=view.CheckSpace(tree,cancel);
                    Need(!tree.Partial && !tree.Faulted && tree.VolumeSpace.Consistent &&
                        space.Consistent && space.CountedFreeBytes==(long)expected.FreePages*B,
                        "allocation readback");
                    tree.Verify(true,cancel);
                    box.VerifyStable(cancel);
                    progress?.Invoke(file.Length,file.Length);
                }

                sealed class Readback(Target owner,ExistingVolume expected,bool clean,
                    CancellationToken cancel):ISource
                {
                    readonly byte[] buffer=new byte[Window];
                    public long Length=>expected.Length;
                    public void Read(long at,Span<byte> dest)=>ReadWindow(at,dest,null);

                    // Only the ordered, complete clean pass measures bytes.
                    // Random metadata and file reads never contribute twice.
                    internal void ReadWindow(long at,Span<byte> dest,Action<long,ReadOnlySpan<byte>>? measure)
                    {
                        Bounds.Require(Length,at,dest.Length);
                        var stage=clean?PublicationStage.Clean:PublicationStage.Blank;
                        while(dest.Length>0)
                        {
                            owner.Ready(cancel);
                            var part=buffer.AsSpan(0,Math.Min(Window,dest.Length));
                            expected.CopyTo(at,part);
                            if(!clean && at<B)
                                owner.opening.AsSpan((int)at,Math.Min(B-(int)at,part.Length)).CopyTo(part);
                            measure?.Invoke(at,part);
                            owner.Compare(stage,at,part,dest[..part.Length],cancel);
                            dest=dest[part.Length..];
                            at+=part.Length;
                        }
                    }
                    public void Dispose()=>Array.Clear(buffer);
                }
            }
        }
    }
}

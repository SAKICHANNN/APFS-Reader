namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        internal sealed partial class Publication
        {
            internal sealed partial class Target
            {
                // Only adjacent data pages may share a transfer. The check of
                // the old range precedes the write. The second pass refetches
                // every journal record after the payload barrier.
                int TransferPayload(Revision plan,int start,CancellationToken cancel)
                {
                    const PublicationStage stage=PublicationStage.Payload;
                    int end=checked(start+plan.payload.Count);
                    Need(end<=plan.writes.Count && (end==plan.writes.Count || plan.writes[end].Stage!=stage),
                        "unexpected payload count");
                    int size=Math.Min(Window/B,end-start)*B;
                    var previous=new byte[size];
                    var expected=new byte[size];
                    var actual=new byte[size];
                    try
                    {
                        Pass(false);
                        Sync(stage,cancel);
                        Pass(true);
                        return end;
                    }
                    finally
                    {
                        Array.Clear(previous);
                        Array.Clear(expected);
                        Array.Clear(actual);
                    }

                    void Pass(bool verify)
                    {
                        using var records=new JournalWindow();
                        for(int i=start;i<end;)
                        {
                            Ready(cancel);
                            int first=plan.writes[i].At;
                            int limit=Math.Min(end-i,Window/B-first%(Window/B));
                            int pages=0;
                            while(pages<limit && plan.writes[i+pages].At==first+pages)
                            {
                                var write=plan.writes[i+pages];
                                Need(write.Stage==stage && current.allocation.Ordinary(write.At),
                                    "invalid data transfer");
                                records.Read(write.Page).CopyTo(expected.AsSpan(pages*B,B));
                                pages++;
                            }
                            int bytes=pages*B;
                            Need(bytes>0 && first<=current.BlockCount-pages,"invalid payload range");
                            long at=(long)first*B;
                            var given=expected.AsSpan(0,bytes);
                            var scratch=actual.AsSpan(0,bytes);
                            if(verify)Compare(stage,at,given,scratch,cancel);
                            else
                            {
                                var before=previous.AsSpan(0,bytes);
                                current.CopyTo(at,before);
                                Put(stage,first,before,given,scratch,cancel);
                            }
                            i+=pages;
                        }
                    }
                }
            }
        }
    }
}

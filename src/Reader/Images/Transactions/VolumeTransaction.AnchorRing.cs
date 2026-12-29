namespace Apfs.Reader.Transactions;

internal sealed partial class VolumeTransaction
{
    // The first surviving main slot has no complete predecessor. Only
    // cumulative totals and the timestamps predating the window can be
    // carried in. Bound them, enforce conservation and reconstruct all
    // static bytes. Later transitions must reproduce the receipt exactly.
    void RestoreOldCounters(ReadOnlySpan<byte> stored)
    {
        ulong allocated=U64(stored,224),freed=U64(stored,232);
        ulong oldWrites=Xid-2;
        Need(freed>=4+oldWrites*4 && freed<=4+oldWrites*(ulong)(SlotPages(layout)-3) &&
            allocated>=freed && allocated-freed==(ulong)(Current.Header-first+1),
            "inconsistent allocation history");
        var volume=Page(Current.Header);
        W64(volume,224,allocated);
        W64(volume,232,freed);
        ulong upper=Modified+1;
        for(int i=1;i<8 && i<Generation-1;i++)
        {
            int at=320+48*i;
            ulong stamp=U64(stored,at+32);
            Need(stamp>Created && stamp<=upper,"invalid prior publication times");
            "APFS Reader"u8.CopyTo(volume[at..]);
            W64(volume,at+32,stamp);
            W64(volume,at+40,Xid-(ulong)i);
            upper=stamp;
        }
        Seal(volume);
    }

    // Prime only the writer's static templates, never the source's free
    // lists. The circular order follows from one FIFO rotation per XID.
    // The predecessor's NX was retired. The map remains until next write.
    void PrimeRing(byte[] disk)
    {
        var cp=Page(Prior.Map);
        Page(layout.Map(1)).CopyTo(cp);
        W64(cp,8,(ulong)Prior.Map);
        W64(cp,16,Xid-1);
        for(int i=0;i<4;i++)W64(cp,72+i*40,(ulong)(Prior.Data+i));
        Seal(cp);
        Compare(disk,Prior.Map,1);
        Need(!disk.AsSpan((Prior.Map+1)*B,B).ContainsAnyExcept((byte)0),"unretired old descriptor");
        Page(layout.Map(1)+1).CopyTo(Page(Prior.Map+1));
        Page(layout.Cib(1)).CopyTo(Page(Prior.Cib));
        work.AsSpan(layout.DataStart*B,4*B).CopyTo(work.AsSpan(Prior.Data*B,4*B));
        var sm=Page(Prior.Data+1);
        int n=layout.SlotCount,active=Prior.Slot-layout.PoolMap,tail=(active+n-1)%n;
        W16(sm,320,(active+1)%n);
        W16(sm,322,tail);
        W16(sm,344,active);
        for(int i=0;i<n;i++)W16(sm,352+2*i,i==active || i==tail?ushort.MaxValue:(i+1)%n);

        // Each transaction added its metadata suffix, CIB, four ephemeral
        // objects, CP map, NX and block zero. Check the surviving baseline
        // against the possible range, then replay the three exact deltas.
        ulong seals=U64(disk,(Current.Map+1)*B+984);
        ulong added=(ulong)(next-dataEnd+7),initial=U64(Page(0),984),oldWrites=Xid-2;
        Need(seals>=added+initial+15*oldWrites &&
            seals<=added+initial+(1536+MetadataReserve+8)*oldWrites,"invalid NX checksum baseline");
        W64(Page(0),984,seals-added);
    }
}

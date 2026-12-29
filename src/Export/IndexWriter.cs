using Apfs.Core;
using System.Security.Cryptography;
using System.Text.Json;
namespace Apfs.Export;

public sealed partial class DirectoryIndex
{
    // Decide the header before hashing a single byte. Walk only the existing
    // metadata and use bounded depth, without a second breadth-first queue.
    static bool HasIdentityNotice(Entry folder,CancellationToken cancel,int depth=0)
    {
        Require(depth<=256);
        foreach(var entry in folder.Children)
        {
            cancel.ThrowIfCancellationRequested();
            if(entry.IdentityNotice!=null || entry.IsFolder && HasIdentityNotice(entry,cancel,depth+1))return true;
        }
        return false;
    }
    internal static IndexOrigin Describe(Catalog catalog,Guid? container=null,string? imageFormat=null,long? zeros=null,
        CancellationToken cancel=default)
        =>new(Signature,HasIdentityNotice(catalog.Root,cancel)?IdentityVersion:LegacyVersion,
            DateTime.UtcNow,container,catalog.Volume.Uuid,catalog.Volume.Name,catalog.Volume.Xid,
            catalog.Space?.Checkpoint,catalog.Snapshot?.Xid,catalog.Historical,catalog.Partial,
            catalog.Stats.UnreachableFiles,catalog.DetachedSummary.Eligible,catalog.SpaceReview?.Consistent,
            imageFormat,zeros);

    internal static IndexRow Capture(Entry e,int number,IndexRow? parent)
    {
        int unavailable=0;
        foreach(var a in e.Attributes)if(!a.Readable)unavailable++;
        var record=new IndexRecord(number,parent?.Number??-1,e.ObjectId,e.Name,e.Renamed?e.OriginalName:null,e.Kind,
            e.Kind==EntryKind.File?e.Length:null,e.CreatedUtc,e.ModifiedUtc,e.Children.Count,e.MissingBranches,
            e.ReportedChildren,e.Readable,e.UsesCompression,e.Attributes.Count,e.Resource!=null,
            unavailable,e.Allocation,e.Problem);
        if(e.IdentityNotice!=null)record=record with {IdentityNotice=e.IdentityNotice};
        return new(record,parent);
    }

    // Pure metadata serialization. No call into the APFS source from this
    // method, including for extension classification and attribute status.
    internal static (string Digest,IndexTotals Totals) Write(Stream stream,IndexOrigin origin,Entry root,
        long available=MaxBytes,IProgress<ScanProgress>? progress=null,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        Validate(origin);
        var counts=new Accounting();
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long written=0,after=0;
        void Emit<T>(T line)
        {
            byte[] raw=JsonSerializer.SerializeToUtf8Bytes(line,Json);
            written+=raw.Length+1;
            if(raw.Length>=MaxLine || written>MaxBytes)
                throw new NotSupportedException("离线目录超出单行或 512 MiB 的总量上限。");
            if(written>available)throw new IOException("目标磁盘没有足够空间保存离线目录。");
            stream.Write(raw);stream.WriteByte(10);
            sha.AppendData(raw);sha.AppendData("\n"u8);
        }
        Emit(origin);
        int position=0;
        var folders=new Queue<(Entry Folder,IndexRow Row)>();
        void Add(Entry item,IndexRow? parent)
        {
            cancel.ThrowIfCancellationRequested();
            if(position>MaxEntries)throw new NotSupportedException("离线目录最多保存一百万个可见项目。");
            var row=Capture(item,position++,parent);
            counts.Add(row);
            Emit(row.Record);
            if(item.IsFolder && row.Children>0)folders.Enqueue((item,row));
            if((position&255)==1 && Environment.TickCount64>=after)
            {
                progress?.Report(new("保存目录信息，不读取文件正文",position-1));
                after=Environment.TickCount64+100;
            }
        }
        Add(root,null);
        while(folders.TryDequeue(out var parent))
            foreach(var item in parent.Folder.Children)Add(item,parent.Row);
        cancel.ThrowIfCancellationRequested();
        Require(origin.Version==counts.Version);
        var totals=counts.Totals;
        Emit(new End(Signature,Convert.ToHexStringLower(sha.GetCurrentHash()),totals));
        return (Convert.ToHexStringLower(sha.GetHashAndReset()),totals);
    }

    internal static SavedIndex Save(Catalog catalog,Guid container,int? physicalDisk,string? imageFormat,long? zeros,
        string destination,IProgress<ScanProgress>? progress,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        using var folder=new OutputDirectory(destination,cancel,physicalDisk);
        var guard=new OutputGuard(catalog);
        var state=catalog.Access.State;
        catalog.Verify(true,cancel);
        var origin=Describe(catalog,container,imageFormat,zeros,cancel);
        using var output=folder.NewReport(out string path,directoryIndex:true);
        var file=output.Stream;
        var expected=Write(file,origin,catalog.Root,folder.Free-1048576,progress,cancel);
        file.Flush(true);
        long length=file.Position;
        if(file.Length!=length)throw new IOException("写入后的目录文件长度不同。");
        file.Position=0;
        // Before publication, parse every row from the actual destination
        // handle and require the digest computed as records were written.
        var readback=Load(file,expected.Digest,cancel,progress);
        if(readback.Origin!=origin || readback.Totals!=expected.Totals)
            throw new InvalidDataException("离线目录回读不一致，未发布。");
        catalog.Verify(true,cancel);
        if(!ReferenceEquals(state,catalog.Access.State) || catalog.Faulted)
            throw new IOException("目录状态已变化，未发布离线目录。");
        cancel.ThrowIfCancellationRequested();
        output.Publish(null,guard,cancel);
        return new(path,length,expected.Digest,origin,expected.Totals);
    }
}

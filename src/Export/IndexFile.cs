using Apfs.Core;
using System.Security.Cryptography;
using System.Text.Json;
namespace Apfs.Export;

public sealed partial class DirectoryIndex
{
    // The reader uses a fixed buffer and retains no input string for a path.
    // It never asks the file system about any name declared by the index.
    sealed class Lines(Stream file,long size,CancellationToken cancel):IDisposable
    {
        readonly byte[] bytes=new byte[65536];
        readonly IncrementalHash digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int first,last;
        public long Processed {get;private set;}
        public string Hash=>Convert.ToHexStringLower(digest.GetCurrentHash());

        public T Read<T>() where T:class
        {
            cancel.ThrowIfCancellationRequested();
            int n,searched=0;
            for(;;)
            {
                n=bytes.AsSpan(first+searched,last-first-searched).IndexOf((byte)10);
                if(n>=0){n+=searched;break;}
                searched=last-first;
                if(last-first>=MaxLine)throw new InvalidDataException("离线目录的单条记录过长。");
                if(first>0)
                {
                    Buffer.BlockCopy(bytes,first,bytes,0,last-first);
                    last-=first;first=0;
                }
                int take=(int)Math.Min(bytes.Length-last,size-Processed-last);
                if(take<=0)throw new InvalidDataException("离线目录缺少完整的结束记录。");
                int read=file.Read(bytes,last,take);
                if(read==0)throw new InvalidDataException("离线目录提前结束。");
                last+=read;
            }
            if(n is <=0 or >=MaxLine || bytes[first]!='{' || bytes[first+n-1]!='}')
                throw new InvalidDataException("离线目录中的行标记或长度无效。");
            var record=JsonSerializer.Deserialize<T>(bytes.AsSpan(first,n),Json)
                ??throw new InvalidDataException("离线目录包含空记录。");
            digest.AppendData(bytes.AsSpan(first,n+1));
            first+=n+1;
            Processed+=n+1;
            return record;
        }
        public void Finish()
        {
            if(first!=last || Processed!=size || file.ReadByte()!=-1)
                throw new InvalidDataException("离线目录的结束记录之后还有额外内容。");
        }
        public void Dispose()
        {
            digest.Dispose();
            Array.Clear(bytes);
        }
    }
    static bool IsDigest(string hash)=>hash.Length==64 && hash.All(char.IsAsciiHexDigit);
    static void CheckDigest(string? expected)
    {
        if(expected!=null && !IsDigest(expected))throw new ArgumentException("请提供完整的目录文件 SHA-256。");
    }
    static bool Same(string a,string b)=>string.Equals(a,b,StringComparison.OrdinalIgnoreCase);

    public static DirectoryIndex Open(string path,string? expected=null,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        CheckDigest(expected);
        var name=WindowsNames.FullLocalPath(path,file:true);
        using var folder=OutputDirectory.ForAudit(Path.GetDirectoryName(name)??throw new IOException("请选择离线目录文件。"),cancel);
        using var input=folder.ReadFile(Path.GetFileName(name));
        var before=WindowsInput.Stamp(input.SafeFileHandle,false);
        var result=Load(input,expected,cancel,progress);
        if(WindowsInput.Stamp(input.SafeFileHandle,false)!=before)throw new IOException("读取时离线目录文件已变化，请重新打开。");
        cancel.ThrowIfCancellationRequested();
        return result;
    }

    internal static DirectoryIndex Load(Stream input,string? expected=null,CancellationToken cancel=default,
        IProgress<ScanProgress>? progress=null)
    {
        cancel.ThrowIfCancellationRequested();
        CheckDigest(expected);
        long size=input.Length;
        if(input.Position!=0 || size is <=0 or >MaxBytes)throw new InvalidDataException("离线目录为空或超过 512 MiB。");
        using var lines=new Lines(input,size,cancel);
        try
        {
            var origin=lines.Read<IndexOrigin>();
            Validate(origin);
            var list=new List<IndexRow>();
            var counts=new Accounting();
            long remaining=1,after=0;
            int cursor=0;
            while(remaining!=0)
            {
                var record=lines.Read<IndexRecord>();
                int n=list.Count;
                Require(record.Number==n && n<=MaxEntries);
                IndexRow? parent=null;
                if(n>0)
                {
                    while(cursor<n && list[cursor].Children==0)cursor++;
                    Require(cursor<n && record.Parent==cursor);
                    parent=list[cursor];
                    if(parent.FirstChild<0)parent.FirstChild=n;
                    if((long)parent.FirstChild+parent.Children==n+1L)cursor++;
                }
                var row=new IndexRow(record,parent);
                counts.Add(row);
                remaining=remaining-1+record.Children;
                Require(n+remaining<=MaxEntries);
                list.Add(row);
                if((n&255)==0 && Environment.TickCount64>=after)
                {
                    progress?.Report(new("读取离线目录",lines.Processed,size));
                    after=Environment.TickCount64+100;
                }
            }
            string body=lines.Hash;
            var end=lines.Read<End>();
            lines.Finish();
            Require(origin.Version==counts.Version && end.EndOf==Signature && counts.Totals==end.Totals);
            if(!body.Equals(end.BodySha256,StringComparison.Ordinal))throw new InvalidDataException("离线目录的内容与文件尾摘要不同。");
            string sha=lines.Hash;
            if(expected!=null && !Same(expected,sha))throw new InvalidDataException("目录文件与提供的独立 SHA-256 不符。");
            progress?.Report(new("读取离线目录",size,size));
            cancel.ThrowIfCancellationRequested();
            return new(list.ToArray(),origin,end.Totals,sha,size,expected!=null);
        }
        catch(Exception ex)when(ex is JsonException or OverflowException or ArgumentException)
        {
            throw new InvalidDataException("离线目录的字段、文本或数值无效。",ex);
        }
    }
}

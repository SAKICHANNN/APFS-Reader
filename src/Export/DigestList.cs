using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Apfs.Export;

public enum DigestFormat { Sha256Sums, TransferList }
public sealed record ExpectedFile(int Number,string Path,string Sha256,long? Length);

/// Strictly parse the complete list in a bounded local file. Only a selected
/// APFS folder is ever searched. List paths never reach the host filesystem.
public sealed class DigestList
{
    const int MaxInput=64<<20,MaxRows=300_000,MaxNameChars=32<<20,MaxPath=32768;
    static readonly UTF8Encoding Utf8=new(false,true);
    public DigestFormat Format {get;}
    public IReadOnlyList<ExpectedFile> Entries {get;}
    public string Sha256 {get;}
    public bool Pinned {get;}
    public long? TotalBytes {get;}
    public int ChangedNames {get;}
    public string Label=>Format==DigestFormat.TransferList?"迁移记录 JSON":"SHA256SUMS 文本";

    DigestList(DigestFormat format,Builder parsed,string digest,bool pinned)
    {
        Format=format;Entries=parsed.Rows.AsReadOnly();Sha256=digest;Pinned=pinned;
        TotalBytes=format==DigestFormat.TransferList?parsed.Bytes:null;
        ChangedNames=parsed.Changed;
    }
    DigestList(DigestList original)
    {
        Format=original.Format;Entries=original.Entries;Sha256=original.Sha256;Pinned=true;
        TotalBytes=original.TotalBytes;ChangedNames=original.ChangedNames;
    }
    internal DigestList Pin(string trusted)
    {
        if(!Digest(trusted) || !trusted.Equals(Sha256,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("指纹与已载入的清单不一致。未读取独立记录。");
        return Pinned?this:new DigestList(this);
    }

    public static DigestList Open(string filename,string? expected=null,CancellationToken cancel=default)
    {
        cancel.ThrowIfCancellationRequested();
        if(expected!=null && !Digest(expected))throw new ArgumentException("请提供完整的清单 SHA-256。");
        var path=Apfs.Core.WindowsNames.FullLocalPath(filename,file:true);
        using var folder=OutputDirectory.ForAudit(Path.GetDirectoryName(path)??throw new IOException("请选择清单文件。"),cancel);
        using var file=folder.ReadFile(Path.GetFileName(path));
        if(file.Length is <=0 or >MaxInput)throw new InvalidDataException("清单为空或超过 64 MiB。");
        var bytes=new byte[checked((int)file.Length)];
        try
        {
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for(int p=0;p<bytes.Length;)
            {
                cancel.ThrowIfCancellationRequested();
                int n=Math.Min(1<<16,bytes.Length-p);
                file.ReadExactly(bytes,p,n);hash.AppendData(bytes,p,n);p+=n;
            }
            if(file.ReadByte()!=-1)throw new IOException("清单读取期间长度发生变化。");
            var digest=Convert.ToHexStringLower(hash.GetHashAndReset());
            if(expected!=null && !expected.Equals(digest,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("清单的 SHA-256 与提供的摘要不同，未开始核对。");
            return Parse(bytes,digest,expected!=null,cancel);
        }
        finally{CryptographicOperations.ZeroMemory(bytes);}
    }
    static bool Digest(string text)=>text.Length==64 && text.All(char.IsAsciiHexDigit);
    static void Need(bool ok){if(!ok)throw new InvalidDataException("项目格式不正确。");}
    internal static string Canonical(string path)
    {
        if(path.StartsWith("./",StringComparison.Ordinal))path=path[2..];
        Need(path.Length is >0 and <=MaxPath && !path.Contains('\\') && !path.Contains(':'));
        int parts=0;
        foreach(var range in path.AsSpan().Split('/'))
        {
            var part=path.AsSpan()[range];
            Need(++parts<=256 && !part.IsEmpty && part is not ("." or "..") && part.Length<=1024 &&
                Utf8.GetByteCount(part)<=1024);
        }
        Need(!Apfs.Core.WindowsNames.HasDisplayControl(path));
        return path;
    }
    sealed class Builder
    {
        public readonly List<ExpectedFile> Rows=[];
        readonly HashSet<string> names=new(StringComparer.Ordinal);
        int chars;
        public long Bytes {get;private set;}
        public int Changed {get;private set;}
        public void Add(string path,string sha,long? size,string? original=null)
        {
            if(Rows.Count>=MaxRows)throw new InvalidDataException("清单超过 300,000 项，请分批核对。");
            Need(Digest(sha) && size is null or >=0);
            string name=Canonical(path);
            if(!names.Add(name))throw new InvalidDataException("清单有重复路径。请保留每个路径唯一的记录。");
            chars=checked(chars+name.Length);
            if(chars>MaxNameChars)throw new InvalidDataException("清单路径总长度超过上限。");
            if(original!=null && Canonical(original)!=name)Changed++;
            Bytes=checked(Bytes+size.GetValueOrDefault());
            Rows.Add(new(Rows.Count+1,name,sha.ToLowerInvariant(),size));
        }
    }

    static bool Blank(byte b)=>b is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t';
    internal static DigestList Parse(ReadOnlySpan<byte> data,string digest,bool pinned,CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if(data.StartsWith(Encoding.UTF8.Preamble))data=data[Encoding.UTF8.Preamble.Length..];
        int start=0;
        while(start<data.Length && Blank(data[start]))start++;
        if(start==data.Length)throw new InvalidDataException("清单没有项目。");
        bool json=data[start]=='[';
        var parsed=new Builder();
        try
        {
            if(json)Transfer(data,parsed,cancel);
            else Sums(data,parsed,cancel);
        }
        catch(Exception ex)when(ex is JsonException or DecoderFallbackException or OverflowException or
            InvalidOperationException or InvalidDataException or FormatException)
        {
            string why=ex is InvalidDataException?ex.Message:"请核对格式和 UTF-8 编码。";
            throw new InvalidDataException($"无法解析清单第 {parsed.Rows.Count+1:N0} 项。"+why,ex);
        }
        if(parsed.Rows.Count==0)throw new InvalidDataException("清单没有项目。");
        return new(json?DigestFormat.TransferList:DigestFormat.Sha256Sums,parsed,digest,pinned);
    }
    static void Sums(ReadOnlySpan<byte> raw,Builder parsed,CancellationToken cancel)
    {
        // GNU untagged format only. Escaped filenames, comments, absolute
        // paths and BSD-format rows are deliberately outside this subset.
        while(!raw.IsEmpty)
        {
            cancel.ThrowIfCancellationRequested();
            int i=raw.IndexOf((byte)'\n');
            var line=i<0?raw:raw[..i];
            raw=i<0?default:raw[(i+1)..];
            if(i>=0 && !line.IsEmpty && line[^1]=='\r')line=line[..^1];
            Need(line.Length is >66 and <=4*MaxPath+68 && line[64]==' ' && line[65] is (byte)' ' or (byte)'*');
            parsed.Add(Utf8.GetString(line[66..]),Utf8.GetString(line[..64]),null);
        }
    }
    static string Text(ref Utf8JsonReader r,int limit)
    {
        Need(r.Read() && r.TokenType==JsonTokenType.String && r.ValueSpan.Length<=limit);
        return r.GetString()!;
    }
    static void Transfer(ReadOnlySpan<byte> raw,Builder parsed,CancellationToken cancel)
    {
        // [original relative path, length, SHA-256, STORED relative path, copied|matched].
        // The original name is informational and can never substitute for the stored one.
        var r=new Utf8JsonReader(raw,new JsonReaderOptions{MaxDepth=2});
        Need(r.Read() && r.TokenType==JsonTokenType.StartArray);
        while(r.Read() && r.TokenType!=JsonTokenType.EndArray)
        {
            cancel.ThrowIfCancellationRequested();
            Need(r.TokenType==JsonTokenType.StartArray);
            var original=Text(ref r,MaxPath*6);
            Need(r.Read() && r.TokenType==JsonTokenType.Number && r.ValueSpan.Length<=19);
            long length=r.GetInt64();
            var hash=Text(ref r,64);
            var stored=Text(ref r,MaxPath*6);
            Need(Text(ref r,7) is "matched" or "copied");
            Need(r.Read() && r.TokenType==JsonTokenType.EndArray);
            parsed.Add(stored,hash,length,original);
        }
        Need(r.TokenType==JsonTokenType.EndArray && !r.Read());
    }
}

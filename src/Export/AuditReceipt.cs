using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
namespace Apfs.Export;

internal sealed record AuditPart(string Path,bool Folder,bool Extra,long Size,string Digest,
    ulong Id,string? Source,string? Attribute);

internal sealed record AuditObservation(string Record,string Path,string Source,ulong ObjectId,string? Attribute,
    long? Size,string? Digest,string? IdentityNotice);

/// Never resolve a path from a receipt until its contents and totals have been checked.
/// A power loss can leave a torn final line. Earlier verified rows are still useful,
/// but can never qualify as a completed batch in the absence of a matching footer.
internal sealed class AuditReceipt
{
    internal const int MaxLines=2_000_000,MaxLine=1<<20,MaxPaths=96<<20;
    internal const long MaxBytes=2_147_483_648,MaxSourceChars=2L*MaxPaths;
    readonly HashSet<string> names=new(StringComparer.OrdinalIgnoreCase);
    int format,plannedFiles,plannedUnavailable,plannedExtra,plannedFolders,failed,skipped,interrupted,chars,rows;
    bool keepIdentity;
    Action<AuditObservation>? observe;
    public int Failed=>failed;
    public int Skipped=>skipped;
    public int Interrupted=>interrupted;
    public int? PlannedFolders=>format>=3?plannedFolders:null;
    public int AlreadyMatched {get;private set;}
    public int MatchedFolders {get;private set;}
    int verifiedWithPrior;
    public int Format=>format;
    bool SingleSupplement=>format is 4 or 7 or 8;
    bool MultiSupplement=>format is 6 or 9;
    bool Supplemented=>SingleSupplement || MultiSupplement;
    public bool InheritedHistoryNeedsReview=>format is 8 or 9;
    long identityChars;
    public string? PreviousReceipt {get;private set;}
    public IReadOnlyList<string> PreviousReceipts {get;private set;}=[];
    // A format 4 supplement never recorded the old comparison's issue count.
    public int? PriorWarnings {get;private set;}=0;
    public int IdentityWarnings {get;private set;}
    public int PriorIdentityWarnings {get;private set;}
    public string? IndependentManifest {get;private set;}
    HashSet<ulong>? isolated;
    HashSet<string>? referencePaths;
    int referenceCount,lastNumber;
    long referenceBytes;
    public int PreviousDifferences {get;private set;}
    long plannedBytes;
    public int Folders {get;private set;}
    public int Files {get;private set;}
    public int Extras {get;private set;}
    public int Planned=>checked(plannedFiles+plannedUnavailable+plannedExtra);
    public int Entries=>Files+Extras;
    public long Bytes {get;private set;}
    public List<AuditPart> Parts {get;}=[];
    public string Hash {get;private set;}="";
    public bool Historical {get;private set;}
    public bool Partial {get;private set;}
    public bool Complete {get;private set;}
    public bool Finished {get;private set;}
    public Guid Volume {get;private set;}
    public ulong Xid {get;private set;}
    public string? Snapshot {get;private set;}
    static void Check(bool test)
    {
        if(!test)throw new InvalidDataException("核对记录结构、路径或统计不一致。");
    }
    static string Text(JsonElement j,string key)=>j.GetProperty(key).GetString()??
        throw new InvalidDataException("核对记录缺少文本。");
    static int Count(JsonElement j,string key)
    {
        int value=j.GetProperty(key).GetInt32();
        Check(value>=0 && value<=MaxLines);
        return value;
    }
    void Begin(JsonElement j)
    {
        format=Count(j,"format");
        Check(format is >=1 and <=9 && Text(j,"algorithm")=="SHA-256");
        if(Supplemented)
        {
            AlreadyMatched=Count(j,"alreadyMatched");
            MatchedFolders=Count(j,"matchedFolders");
        }
        int matched=AlreadyMatched+MatchedFolders;
        Check(matched<=MaxLines);
        if(SingleSupplement)
        {
            PreviousReceipt=Text(j,"previousReceipt");
            Check(PreviousReceipt.Length==64 && PreviousReceipt.All(char.IsAsciiHexDigit));
            PreviousReceipts=Array.AsReadOnly([PreviousReceipt]);
        }
        if(MultiSupplement)
        {
            Check(j.GetProperty("previousReceipt").ValueKind==JsonValueKind.Null);
            var list=j.GetProperty("previousReceipts");
            Check(list.GetArrayLength() is >=2 and <=Supplement.MaxBatches);
            var hashes=new List<string>();
            foreach(var value in list.EnumerateArray())
            {
                var hash=value.GetString()??"";
                Check(hash.Length==64 && hash.All(char.IsAsciiHexDigit) &&
                    !hashes.Contains(hash,StringComparer.OrdinalIgnoreCase));
                hashes.Add(hash);
            }
            PreviousReceipts=hashes.AsReadOnly();
        }
        else Check(!j.TryGetProperty("previousReceipts",out var series) || series.ValueKind==JsonValueKind.Null);
        if(format>=6)PriorWarnings=Count(j,"priorWarnings");
        else
        {
            Check(!j.TryGetProperty("priorWarnings",out var incidents) || incidents.ValueKind==JsonValueKind.Null);
            if(format==4)PriorWarnings=null;
        }
        if(format>=7 || j.TryGetProperty("priorIdentityWarnings",out var previousNames) && previousNames.ValueKind!=JsonValueKind.Null)
        {
            Check(Supplemented);
            PriorIdentityWarnings=Count(j,"priorIdentityWarnings");
        }
        plannedFiles=Count(j,"files");
        plannedUnavailable=Count(j,"unavailable");
        plannedExtra=format>=2?Count(j,"attributes"):0;
        plannedFolders=format>=3?Count(j,"folders"):0;
        plannedBytes=j.GetProperty("bytes").GetInt64();
        Check(plannedBytes>=0 && Planned+plannedFolders<=MaxLines-2);
        if(format is 7 or 8)
        {
            // One prior batch can supply at most one issue per corresponding
            // readable file, stream or folder. Matched parts never contribute.
            Check(matched+PriorWarnings<=MaxLines && PriorWarnings<=plannedFiles+plannedExtra+plannedFolders);
        }
        Historical=j.GetProperty("historical").GetBoolean();
        Partial=j.GetProperty("partial").GetBoolean();
        Snapshot=j.GetProperty("snapshot").GetString();
        Volume=j.GetProperty("volume").GetGuid();
        Xid=j.GetProperty("xid").GetUInt64();
        Check(Volume!=Guid.Empty && Xid!=0);
        if(format==5)
        {
            IndependentManifest=Text(j,"manifestSha256");
            referenceCount=Count(j,"referenceCount");
            Check(IndependentManifest.Length==64 && IndependentManifest.All(char.IsAsciiHexDigit) &&
                referenceCount is >0 and <=300000 && plannedFiles>0 && plannedFiles<=referenceCount &&
                plannedExtra==0 && plannedFolders==0 && plannedUnavailable==0 && Partial && plannedBytes>0 &&
                j.GetProperty("independent").GetBoolean() && Text(j,"root").StartsWith('/'));
            isolated=[];referencePaths=new(StringComparer.Ordinal);
        }
        else Check(!j.TryGetProperty("independent",out _) && !j.TryGetProperty("manifestSha256",out _));
    }
    void End(JsonElement j)
    {
        // Older receipts omit this advisory. A byte match alone never clears
        // an identity question recorded during the copy.
        Check(j.TryGetProperty("IdentityWarnings",out _)?Count(j,"IdentityWarnings")==IdentityWarnings:format<7 && IdentityWarnings==0);
        if(Supplemented)Check(Count(j,"PreviousDifferences")==PreviousDifferences);
        if(format>=7)Check(Count(j,"PriorWarnings")==PriorWarnings);
        else Check(!j.TryGetProperty("PriorWarnings",out _));
        Check(Planned==Count(j,"Planned") && Entries==Count(j,"Verified") &&
              failed==Count(j,"Failed") && skipped==Count(j,"Skipped") &&
              Bytes==j.GetProperty("VerifiedBytes").GetInt64() &&
              (format==1 || Extras==Count(j,"VerifiedAttributes")));
        bool cancelled=j.GetProperty("Cancelled").GetBoolean(),stable=j.GetProperty("Stable").GetBoolean();
        bool error=j.GetProperty("Error").ValueKind!=JsonValueKind.Null;
        if(format==5 && stable)Check(referenceBytes==plannedBytes);
        Check(!stable || (!cancelled && !error && interrupted==0 && Entries+failed+skipped==Planned &&
            (format<3 || Folders==plannedFolders)));
        Check(interrupted==0 || cancelled);
        Complete=j.GetProperty("Complete").GetBoolean();
        Check(Complete==(!cancelled && stable && !error && failed==0 && skipped==0 && Planned==Entries));
        if(Complete)Check(plannedBytes==Bytes && Files==plannedFiles && Extras==plannedExtra && plannedUnavailable==0);
        Finished=true;
    }
    void Item(JsonElement j,string type)
    {
        string relative=Text(j,"relative");
        string source=Text(j,"source");
        string? attr=j.TryGetProperty("attribute",out var value)?value.GetString():null;
        bool extra=attr!=null;
        if(j.TryGetProperty("identityNotice",out var warning) && warning.ValueKind!=JsonValueKind.Null)
        {
            string text=warning.GetString()!;
            Check(type=="verified" && (format==3 || Supplemented) && text.Length<=512 &&
                !string.IsNullOrWhiteSpace(text) && !text.Contains('\0'));
            IdentityWarnings++;
        }
        ulong id=j.GetProperty("id").GetUInt64();
        if(format==5)
        {
            int number=Count(j,"number");
            var expected=new ExpectedFile(number,Text(j,"expectedPath"),Text(j,"expected"),j.GetProperty("size").GetInt64());
            identityChars+=expected.Path.Length;
            Check(type is "verified" or "failed" && !extra && id>=16 && isolated!.Add(id) &&
                number>lastNumber && number<=referenceCount && expected.Length>0 &&
                identityChars<=MaxSourceChars && DigestList.Canonical(expected.Path)==expected.Path &&
                referencePaths!.Add(expected.Path) && source==CandidateBatch.Source(id) &&
                relative==CandidateBatch.OutputName(expected,id) && expected.Sha256.Length==64 &&
                expected.Sha256.All(char.IsAsciiHexDigit));
            referenceBytes=checked(referenceBytes+expected.Length!.Value);
            lastNumber=number;
            Check(referenceBytes<=plannedBytes);
            if(type=="verified")Check(Text(j,"outcome")=="Match" && Text(j,"first")==expected.Sha256);
            else Check(Text(j,"outcome") is "Mismatch" or "Unstable" or "Stopped");
        }
        Check(relative.Length is >0 and <=OutputDirectory.MaxPathChars && !relative.Contains('/') && !Path.IsPathRooted(relative) &&
            source.StartsWith('/') && (!extra || format>=2 && attr!.Length>0));
        if(keepIdentity)
        {
            identityChars+=source.Length+(attr?.Length??0);
            Check(identityChars<=MaxSourceChars);
        }
        string[] parts=relative.Split('\\');
        foreach(var part in parts)
        {
            OutputDirectory.CheckPart(part);
            Check(part.Length<=240);
        }
        if(extra)
        {
            string file=parts[^1];
            Check(parts.Length==2 && parts[0]==id.ToString("X16") &&
                (attr==Apfs.Core.MacAttribute.ResourceName?file=="ResourceFork.bin":
                file.Length is >=8 and <=14 && file.EndsWith(".bin",StringComparison.Ordinal) &&
                file[..^4].All(char.IsAsciiDigit)));
        }
        string path=(extra?"附加数据\\":"文件\\")+relative;
        chars=checked(chars+path.Length);
        Check(chars<=MaxPaths && names.Add(path));
        switch(type)
        {
            case "folder":
                Check(!extra);
                Folders++;
                Parts.Add(new(path,true,false,0,"",id,keepIdentity?source:null,null));
                break;
            case "verified":
                long length=j.GetProperty("size").GetInt64();
                string digest=Text(j,"first");
                Check(length>=0 && digest.Length==64 && digest.All(char.IsAsciiHexDigit) &&
                    Text(j,"second")==digest && Text(j,"readback")==digest);
                if(Supplemented && j.GetProperty("previous").GetString() is string before)
                {
                    Check(before.Length==64 && before.All(char.IsAsciiHexDigit));
                    if(format>=6)verifiedWithPrior++;
                    if(!before.Equals(digest,StringComparison.OrdinalIgnoreCase))PreviousDifferences++;
                }
                Bytes=checked(Bytes+length);
                if(extra)Extras++;else Files++;
                Parts.Add(new(path,false,extra,length,digest,id,keepIdentity?source:null,keepIdentity?attr:null));
                break;
            case "skipped":skipped++;break;
            case "failed":failed++;break;
            case "interrupted":interrupted++;break;
            default:throw new InvalidDataException("核对记录包含未知操作。");
        }
        // Every retained earlier digest implies at least one issue, even if
        // the new bytes match. Multiple old batches can add more for one row.
        if(format>=6)Check(verifiedWithPrior<=PriorWarnings);
        if(format is 7 or 8)Check(PriorWarnings<=verifiedWithPrior+plannedFiles+plannedExtra-Entries+plannedFolders);
        Check(Entries+skipped+failed+interrupted<=Planned && interrupted<=1 &&
            Bytes<=plannedBytes && Files<=plannedFiles && Extras<=plannedExtra && (format<3 || Folders<=plannedFolders));
        // A reported failure is a named observation, never a reusable part.
        // The caller may retain observations only after the whole input passes.
        if(observe!=null)
        {
            var verified=type=="verified"?Parts[^1]:null;
            long? size=verified?.Size;
            if(type=="failed" && j.TryGetProperty("size",out var length))
            {
                size=length.GetInt64();
                Check(size>=0);
            }
            observe(new(type,path,source,id,attr,size,verified?.Digest,warning.ValueKind==JsonValueKind.String?warning.GetString():null));
        }
    }
    void Line(ReadOnlyMemory<byte> memory)
    {
        try
        {
            Check(++rows<=MaxLines && !Finished);
            using var doc=JsonDocument.Parse(memory,new JsonDocumentOptions{MaxDepth=4});
            var j=doc.RootElement;
            var keys=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach(var property in j.EnumerateObject())
                Check(keys.Count<40 && keys.Add(property.Name));
            string type=Text(j,"type");
            if(rows==1){Check(type=="begin");Begin(j);}
            // Both ends must claim the flag with exact spelling. Older formats
            // and individual rows cannot smuggle in any casing of this field.
            if(InheritedHistoryNeedsReview && (rows==1 || type=="end"))
                Check(j.GetProperty(rows==1?"inheritedHistoryNeedsReview":"InheritedHistoryNeedsReview").ValueKind==JsonValueKind.True);
            else Check(!keys.Contains("inheritedHistoryNeedsReview"));
            if(rows==1)return;
            if(type=="end")End(j);
            else Item(j,type);
        }
        catch(Exception ex)when(ex is ArgumentException or JsonException or InvalidOperationException or
            KeyNotFoundException or OverflowException or FormatException or IOException or InvalidDataException)
        {throw new InvalidDataException($"核对记录第 {rows:N0} 行无效。仅支持原始的校验复制记录。",ex);}
    }
    internal sealed class Allowance
    {
        internal long Remaining=MaxBytes,Source=MaxSourceChars;
        internal int Rows=MaxLines,Names=MaxPaths;
    }
    public static AuditReceipt Read(FileStream input,CancellationToken cancel,bool keepIdentity=false,Allowance? allowance=null,
        Action<AuditObservation>? observe=null)
    {
        if(input.Length is <=0 or >MaxBytes)throw new InvalidDataException("核对记录为空或超过大小上限。");
        if(allowance!=null && (allowance.Remaining-=input.Length)<0)
            throw new InvalidDataException("多批核对记录合计超过大小上限。请减少批次。");
        var r=new AuditReceipt{keepIdentity=keepIdentity || observe!=null,observe=observe};
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var line=ArrayPool<byte>.Shared.Rent(MaxLine);
        var chunk=ArrayPool<byte>.Shared.Rent(65536);
        int used=0;
        try
        {
            int n;
            while((n=input.Read(chunk,0,65536))!=0)
            {
                cancel.ThrowIfCancellationRequested();
                hash.AppendData(chunk,0,n);
                var span=chunk.AsSpan(0,n);
                while(!span.IsEmpty)
                {
                    int at=span.IndexOf((byte)10);
                    int count=at<0?span.Length:at;
                    if(count>MaxLine-used)throw new InvalidDataException("核对记录行长度超过上限。");
                    span[..count].CopyTo(line.AsSpan(used));used+=count;
                    if(at<0)break;
                    r.Line(line.AsMemory(0,used));
                    if(allowance!=null && (r.rows>allowance.Rows || r.chars>allowance.Names || r.identityChars>allowance.Source))
                        throw new InvalidDataException("多批核对记录合计超过条数或路径上限。请减少批次。");
                    span=span[(at+1)..];used=0;
                }
            }
            Check(r.rows>0 && (used==0 || !r.Finished));
            if(allowance!=null)
            {
                allowance.Rows-=r.rows;
                allowance.Names-=r.chars;
                allowance.Source-=r.identityChars;
            }
            r.Hash=Convert.ToHexStringLower(hash.GetHashAndReset());
            r.observe=null;
            r.names.Clear();
            r.isolated=null;r.referencePaths=null;
            return r;
        }
        finally{ArrayPool<byte>.Shared.Return(line,true);ArrayPool<byte>.Shared.Return(chunk,true);}
    }
}

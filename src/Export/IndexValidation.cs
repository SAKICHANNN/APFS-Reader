using Apfs.Core;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Apfs.Export;

public sealed partial class DirectoryIndex
{
    internal const int MaxEntries=1_000_000,MaxLine=32768,MaxPath=32000;
    internal const long MaxBytes=512L<<20;
    const string Signature="APFS Reader directory";
    const int LegacyVersion=1,IdentityVersion=2;
    internal sealed record End(string EndOf,string BodySha256,IndexTotals Totals);
    internal static readonly JsonSerializerOptions Json=new()
    {
        Encoder=ReceiptBudget.Encoder,PropertyNamingPolicy=JsonNamingPolicy.CamelCase,MaxDepth=4,
        AllowDuplicateProperties=false,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations=true,RespectRequiredConstructorParameters=true,
        Converters={new JsonStringEnumConverter<EntryKind>(allowIntegerValues:false),
            new JsonStringEnumConverter<AllocationCheck>(allowIntegerValues:false)}
    };
    static void Require(bool ok)
    {
        if(!ok)throw new InvalidDataException("离线目录中的名称、结构、记录或汇总无效。");
    }
    static void Validate(IndexOrigin item)
    {
        Require(item.Format==Signature && item.Version is LegacyVersion or IdentityVersion && item.SavedUtc.Kind==DateTimeKind.Utc &&
            item.Volume!=Guid.Empty && item.Container!=Guid.Empty &&
            item.VolumeName.Length is >0 and <=1024 && !item.VolumeName.Contains('\0') &&
            item.VolumeXid>0 && item.Checkpoint!=0 && item.Snapshot!=0 &&
            item.UnreachableFiles is >=0 and <=2_000_000 && item.IndependentCandidates>=0 &&
            item.IndependentCandidates<=item.UnreachableFiles && (item.Partial || item.SpaceConsistent!=false) &&
            item.ImageFormat is not {Length:>96} && item.ZeroBytes is not <0);
    }
    static void Validate(IndexRecord r)
    {
        Require(Enum.IsDefined(r.Kind) && (!r.Allocation.HasValue || Enum.IsDefined(r.Allocation.Value)) &&
            r.Children is >=0 and <=MaxEntries && r.MissingBranches>=0 && r.ReportedChildren is not <0 &&
            (r.MissingBranches!=0 || r.ReportedChildren==null) && r.Attributes is >=0 and <=2_000_000 &&
            r.UnavailableAttributes>=0 && r.UnavailableAttributes<=r.Attributes && (!r.Resource||r.Attributes>0) &&
            r.CreatedUtc is null or {Kind:DateTimeKind.Utc} && r.ModifiedUtc is null or {Kind:DateTimeKind.Utc} &&
            r.Problem is null or {Length:>0 and <=4096});
        if(r.IdentityNotice is {} notice)
            Require(r.Kind==EntryKind.File && r.ObjectId!=0 && notice.Length<=512 &&
                !string.IsNullOrWhiteSpace(notice) && !notice.Contains('\0'));
        if(r.Number==0)
            Require(r.Name=="" && r.Original==null && r.ObjectId==2 && r.Kind==EntryKind.Folder && r.Parent==-1);
        else
        {
            Require(r.Number is >0 and <=MaxEntries && r.Parent>=0 && r.Parent<r.Number &&
                r.Name.Length is >0 and <=240 && r.Name.IsNormalized());
            try{WindowsInput.CheckPart(r.Name);}
            catch(IOException ex){throw new InvalidDataException("离线目录中含有无法使用的 Windows 显示名。",ex);}
            if(r.Original is {} raw)
                Require(raw.Length is >0 and <=1024 && raw!=r.Name && raw is not ("." or "..") &&
                    !raw.AsSpan().ContainsAny('\0','/'));
        }
        if(r.Kind!=EntryKind.Folder)Require(r.Children==0 && r.MissingBranches==0);
        if(r.Kind==EntryKind.File)
        {
            Require(r.Length is >=0 && r.WithLayout==(r.Problem==null) &&
                (!r.WithLayout || r.Allocation is not (AllocationCheck.IndexOverlap or AllocationCheck.Conflict)));
        }
        else Require(r.Length==null && !r.WithLayout && !r.Compressed && r.Allocation==null &&
            (r.Kind==EntryKind.Folder)==(r.Problem==null));
        if(r.Kind==EntryKind.Ambiguous)Require(r.ObjectId==0);
    }

    // Labels from a saved listing are untrusted, even if the file checksums
    // agree. Keep exact values on disk. Escape invisible directions and control
    // codes on display so they cannot change the surrounding UI or terminal.
    public static string Label(string s)
    {
        StringBuilder? result=null;
        for(int i=0;i<s.Length;i++)
        {
            char c=s[i];
            if(char.IsControl(c) || char.GetUnicodeCategory(s,i) is UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
            {
                result??=new StringBuilder(s.Length+8).Append(s.AsSpan(0,i));
                if(char.IsSurrogatePair(s,i))
                {
                    result.Append(@"\U").Append(char.ConvertToUtf32(s,i).ToString("X8",CultureInfo.InvariantCulture));
                    i++;
                }
                else result.Append(@"\u").Append(((int)c).ToString("X4",CultureInfo.InvariantCulture));
            }
            else result?.Append(c);
        }
        return result?.ToString()??s;
    }

    internal sealed class Accounting
    {
        readonly SortedSet<ulong> directoryIds=[];
        HashSet<string> siblings=new(StringComparer.Ordinal);
        long paths,originals,strings,bytes;
        int entries,folders,files,mapped,issues,gapFolders,branches,aliases,images,videos,audio,docs;
        string? previous;
        int lastParent=-2;
        internal int Version {get;private set;}=LegacyVersion;
        internal IndexTotals Totals=>new(entries,folders,files,mapped,bytes,issues,gapFolders,branches,
            aliases,images,videos,audio,docs);
        internal void Add(IndexRow item)
        {
            IndexRecord r=item.Record;
            Validate(r);
            if(r.IdentityNotice!=null)Version=IdentityVersion;
            if(r.Parent!=lastParent)
            {
                Require(r.Parent>lastParent);
                lastParent=r.Parent;
                previous=null;
                if(siblings.Count>1024)siblings=new(StringComparer.Ordinal);
                else siblings.Clear();
            }
            Require(previous==null || StringComparer.OrdinalIgnoreCase.Compare(previous,r.Name)<0);
            previous=r.Name;
            Require(siblings.Add(item.OriginalName));
            if(item.Folder)Require(directoryIds.Add(item.ObjectId));
            Require(item.Depth<=256 && item.PathChars<=MaxPath &&
                (paths+=item.PathChars)<=161_000_000 && (originals+=item.OriginalChars)<=320_000_000 &&
                (strings+=r.Name.Length+(r.Original?.Length??0)+(r.Problem?.Length??0)+(r.IdentityNotice?.Length??0))<=80_000_000);
            if(r.MissingBranches>0){gapFolders++;branches=checked(branches+r.MissingBranches);}
            if(r.Number==0)return;
            Require(++entries==r.Number);
            if(item.Folder)folders++;
            if(r.Kind==EntryKind.File)files++;
            if(r.WithLayout){mapped++;bytes=checked(bytes+r.Length!.Value);}
            if(item.Issue)issues++;
            if(item.Alias)aliases++;
            switch(item.Group)
            {
                case FileGroup.Images:images++;break;
                case FileGroup.Videos:videos++;break;
                case FileGroup.Audio:audio++;break;
                case FileGroup.Documents:docs++;break;
            }
        }
    }
}

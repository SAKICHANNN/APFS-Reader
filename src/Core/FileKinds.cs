using System.Collections.Frozen;
namespace Apfs.Core;

public enum FileGroup { Other,Images,Videos,Audio,Documents }

/// A suffix hint shared by the live and saved directory browsers. It neither
/// identifies the content nor causes the file to be opened.
public static class FileKinds
{
    static readonly FrozenDictionary<string,FileGroup>.AlternateLookup<ReadOnlySpan<char>> Types=BuildTypes();
    static FrozenDictionary<string,FileGroup>.AlternateLookup<ReadOnlySpan<char>> BuildTypes()
    {
        var types=new Dictionary<string,FileGroup>(StringComparer.OrdinalIgnoreCase);
        void Add(FileGroup category,string list)
        {
            foreach(string ext in list.Split(' '))types.Add("."+ext,category);
        }
        Add(FileGroup.Images,"jpg jpeg heic heif gif png bmp avif webp tiff tif dng raw cr2 cr3 arw rw2 raf nef nrw pef orf srw jxl psd");
        Add(FileGroup.Videos,"mov mp4 m4v mkv avi 3gp webm mpg mpeg mts m2ts ts vob flv wmv");
        Add(FileGroup.Audio,"wav mp3 m4a m4b aiff aac flac ogg opus wma aif");
        Add(FileGroup.Documents,"txt rtf md pdf doc docx xls xlsx ppt pptx odt csv pages numbers keynote epub json");
        return types.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase).GetAlternateLookup<ReadOnlySpan<char>>();
    }
    public static FileGroup Classify(string name)
    {
        var ext=Path.GetExtension(name.AsSpan());
        return Types.TryGetValue(ext,out var kind)?kind:FileGroup.Other;
    }
}

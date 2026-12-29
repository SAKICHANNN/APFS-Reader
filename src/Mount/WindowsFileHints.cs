using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Mount;

// Windows hints have no portable APFS mode bit. A standalone image can
// carry this exact private inline attribute. Never interpret a foreign
// attribute as a path, a stream name or a request to delete anything.
internal static class WindowsFileHints
{
    internal const string Name="APFSReader.WindowsFileHints";
    internal const uint SystemFile=4,Temporary=0x100,NotIndexed=0x2000,Mask=SystemFile|Temporary|NotIndexed;
    internal const int Length=12;

    internal static uint Allowed(bool folder)=>folder?SystemFile|NotIndexed:Mask;

    // Preserve old output byte for byte. Older builds reject a System hint
    // on export, and a stray bit in a v1 attribute cannot enable it.
    static ReadOnlySpan<byte> Marker(uint flags)=>(flags&SystemFile)==0?"APFSWIN1"u8:"APFSWIN2"u8;
    internal static bool Valid(uint flags,bool folder)=>flags!=0 && (flags&~Allowed(folder))==0;

    internal static void Write(Span<byte> target,uint flags,bool folder)
    {
        if(target.Length!=Length || !Valid(flags,folder))throw new InvalidDataException("Invalid Windows file hints.");
        Marker(flags).CopyTo(target);
        WriteUInt32LittleEndian(target[8..],flags);
    }

    internal static uint Decode(ReadOnlySpan<byte> data,bool folder)
    {
        if(data.Length!=Length)return 0;
        uint flags=ReadUInt32LittleEndian(data[8..]);
        return Valid(flags,folder) && data[..8].SequenceEqual(Marker(flags))?flags:0;
    }

    internal static uint Read(Catalog source,Entry entry)
    {
        if(entry.Parent==null || !(entry.IsFolder || entry.Readable) || entry.UsesCompression ||
            entry.Attributes is not [{Name:Name,Length:Length,IsEmbedded:true,Readable:true} attr])return 0;
        Span<byte> bytes=stackalloc byte[Length];
        source.Read(entry,0,bytes,attr);
        return Decode(bytes,entry.IsFolder);
    }
}

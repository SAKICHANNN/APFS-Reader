using Apfs.Core;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Apfs.Mount;

// Windows hints have no portable APFS mode bit. A standalone image can
// carry this exact private inline attribute. Never interpret a foreign
// attribute as a path, a stream name or a request to delete anything.
internal static class WindowsFileHints
{
    internal const string Name="APFSReader.WindowsFileHints";
    internal const uint Temporary=0x100,NotIndexed=0x2000,Mask=Temporary|NotIndexed;
    internal const int Length=12;

    internal static uint Allowed(bool folder)=>folder?NotIndexed:Mask;
    internal static bool Valid(uint flags,bool folder)=>flags!=0 && (flags&~Allowed(folder))==0;

    internal static void Write(Span<byte> target,uint flags,bool folder)
    {
        if(target.Length!=Length || !Valid(flags,folder))throw new InvalidDataException("Invalid Windows file hints.");
        "APFSWIN1"u8.CopyTo(target);
        WriteUInt32LittleEndian(target[8..],flags);
    }

    internal static uint Decode(ReadOnlySpan<byte> data,bool folder)
    {
        if(data.Length!=Length || !data[..8].SequenceEqual("APFSWIN1"u8))return 0;
        uint flags=ReadUInt32LittleEndian(data[8..]);
        return Valid(flags,folder)?flags:0;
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

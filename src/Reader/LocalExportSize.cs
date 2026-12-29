using System.Globalization;

namespace Apfs.Reader;

// Only the two lengths cross the offer boundary. The manager checks its
// own destination before commit. The worker never sees a destination path.
internal readonly record struct LocalExportSize(long ImageBytes,long Prefix)
{
    public override string ToString()=>FormattableString.Invariant($"local-fit-v1/{ImageBytes}/{Prefix}");
    internal static string Encode(SparseExport plan)=>new LocalExportSize(plan.Length,plan.Prefix).ToString();

    internal static LocalExportSize Parse(string? text)
    {
        if(text is not {Length:>0 and <=64} || text.Split('/') is not ["local-fit-v1",var image,var prefix] ||
            !long.TryParse(image,NumberStyles.None,CultureInfo.InvariantCulture,out long length) ||
            !long.TryParse(prefix,NumberStyles.None,CultureInfo.InvariantCulture,out long budget) ||
            !NativeImages.SizesMiB.Any(mib=>length==((long)mib<<20)) ||
            budget<=0 || budget>length || budget%(4L<<20)!=0)
            throw new InvalidDataException("Invalid local drive space estimate.");
        var result=new LocalExportSize(length,budget);
        if(result.ToString()!=text)throw new InvalidDataException("Noncanonical local drive space estimate.");
        return result;
    }
}

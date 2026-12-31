using Apfs.Core;
using Apfs.Reader.Images;
using System.Text;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        static readonly byte[] tagName=Encoding.UTF8.GetBytes(FinderTags.AttributeName);
        HashSet<ImageTreeRecord>? parsedTags;

        static bool TagRow(ImageTreeRecord row)=>Type(row)==4 && row.Key.Length==11+tagName.Length &&
            row.Key[^1]==0 && row.Key.AsSpan(10,tagName.Length).SequenceEqual(tagName);

        // A supported Finder tag list stays on its original inode, byte for
        // byte. No tag property list is serialized by the writer. The catalog
        // decoder has already checked the key length, terminator and order.
        bool KeepAttribute(ImageTreeRecord row)
        {
            if(BoundHint(row))return true;
            if(!TagRow(row) || Id(row)<16)return false;
            if(parsedTags?.Contains(row)==true)return true;
            ReadOnlySpan<byte> value=row.Value;
            // Apple File System Reference, j_xattr_val_t and j_xattr_flags.
            // Only XATTR_DATA_EMBEDDED with no additional flags is eligible.
            const int maximum=3804;
            if(value.Length is <=4 or >=(4+maximum) || value.U16(0)!=2 || value.U16(2)!=value.Length-4)
                return false;
            _=FinderTags.Parse(value[4..].ToArray(),cancel);
            (parsedTags??=[]).Add(row);
            return true;
        }

        // A rename keeps its source inode. Replacing the destination or
        // unlinking its last name would silently discard the Mac labels.
        void RequireRemovable(ulong file)=>Need(
            rows.All(r=>Id(r)!=file || Type(r)!=4 || BoundHint(r)),"protected file metadata");

        void VerifyTags(ExistingVolume next)
        {
            using var retained=next.Catalog.Records.Where(TagRow).GetEnumerator();
            foreach(var old in source.Catalog.Records.Where(TagRow))
            {
                cancel.ThrowIfCancellationRequested();
                Need(retained.MoveNext() && SameAttribute(old,retained.Current),"Finder tags changed");
            }
            Need(!retained.MoveNext(),"unexpected Finder tags");
        }
    }
}

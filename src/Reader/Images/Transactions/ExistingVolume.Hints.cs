using Apfs.Mount;
using Apfs.Reader.Images;

namespace Apfs.Reader.Transactions;

internal sealed partial class ExistingVolume
{
    internal sealed partial class Revision
    {
        // Allow only the exact inline row projected for this inode at
        // the preceding checkpoint. A matching name alone proves nothing.
        Dictionary<ulong,ImageTreeRecord>? hintRows;
        static uint Hints(WorkspaceContent info)=>info.Attributes&WindowsFileHints.Mask;

        void BindAttributes(Binding binding)
        {
            BindMode(binding);
            uint bits=Hints(binding.Info);
            if(bits==0)return;
            Need(binding.File>=16 && WindowsFileHints.Valid(bits,binding.Folder),"unbound file hint");
            var row=FreshCatalog.Hint(binding.File,bits,binding.Folder);
            hintRows??=[];
            if(!hintRows.TryAdd(binding.File,row))
                Need(SameAttribute(row,hintRows[binding.File]),"aliases disagree about file hints");
        }

        static bool SameAttribute(ImageTreeRecord a,ImageTreeRecord b)=>
            a.Key.AsSpan().SequenceEqual(b.Key) && a.Value.AsSpan().SequenceEqual(b.Value);

        bool BoundHint(ImageTreeRecord row)=>Type(row)==4 && hintRows!=null &&
            hintRows.TryGetValue(Id(row),out var expected) && SameAttribute(row,expected);

        void RemoveHint(ulong id)
        {
            if(hintRows==null || !hintRows.Remove(id,out var expected))return;
            Need(rows.RemoveAll(r=>SameAttribute(r,expected))==1,"missing or repeated file hint");
        }

        void CopyHints(ulong id,WorkspaceContent next,Binding? before)
        {
            uint old=before==null?0:Hints(before.Info),bits=Hints(next);
            if(old==bits)return;
            if(old!=0)RemoveHint(id);
            if(bits==0)return;
            Need(id>=16 && WindowsFileHints.Valid(bits,next.Data==null) &&
                rows.All(r=>Id(r)!=id || Type(r)!=4 || TagRow(r) && KeepAttribute(r)),"unrelated or unsupported extended attribute");
            rows.Add(FreshCatalog.Hint(id,bits,next.Data==null));
        }
    }
}

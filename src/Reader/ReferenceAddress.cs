using Apfs.Core;
using Apfs.Export;
namespace Apfs.Reader;

public sealed partial class VersionComparison
{
    // This path belongs to the reference version. Never translate through
    // the current version, where the same display name can denote a new file.
    public Entry? FindReferenceEntry(string path,PathMode mode,CancellationToken cancel)=>
        PathLookup.For(ReferenceTree.Root,mode,cancel)(path);
}

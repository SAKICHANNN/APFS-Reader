using Apfs.Core;

namespace Apfs.Export;

// Capture the catalog decision used to authorize the operation, not just its
// fault bit. A newly discovered conflict may block a stream without failing
// any unrelated file in the same catalog.
internal sealed class OutputGuard(Catalog catalog)
{
    readonly Restrictions? approved=catalog.Access.State;
    internal SpaceAccess Gate=>catalog.Access;

    internal void Check()
    {
        if(catalog.Faulted)throw new IOException(catalog.Failure??"来源已经断开。");
        if(!ReferenceEquals(approved,catalog.Access.State))
            throw new IOException("读取限制已变化，已停止本次保存。请重新检查来源和所选范围。");
    }
}

using Serve100.Game;

namespace Serve100.Tests;

internal static class Client110ExpiryTestScope
{
    internal static async Task Run(bool disableFixed, Func<Task> run)
    {
        // 与 110CN 宿主初始化顺序一致，在构造资源目录之前设置期限模式。
        var priorFixed = LocalFixedExpirationPolicy.DisableFixedExpirations;
        var priorAll = LocalFixedExpirationPolicy.DisableAllItemExpirations;
        var priorWire = LocalFixedExpirationPolicy.ExtendFixedExpirationsOnWire;
        try
        {
            LocalFixedExpirationPolicy.DisableFixedExpirations = disableFixed;
            LocalFixedExpirationPolicy.DisableAllItemExpirations = disableFixed;
            LocalFixedExpirationPolicy.ExtendFixedExpirationsOnWire = disableFixed;
            await run();
        }
        finally
        {
            LocalFixedExpirationPolicy.DisableFixedExpirations = priorFixed;
            LocalFixedExpirationPolicy.DisableAllItemExpirations = priorAll;
            LocalFixedExpirationPolicy.ExtendFixedExpirationsOnWire = priorWire;
        }
    }
}

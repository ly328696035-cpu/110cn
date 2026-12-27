namespace Serve100.Tests;

public static partial class Client110LegionPreBakalTests
{
    private static async Task PreBakalConsecutivePartyAutoStarts()
    {
        await using var f = await CreatePreBakalPairAsync();
        await FormPreBakalPairAsync(f);

        // 非严格模式下，同一支队伍可以连续从入口开战，不再单独请求开始。
        Guid first = await ClearPreBakalPartyRoundAsync(f, 1);
        Guid second = await ClearPreBakalPartyRoundAsync(f, 2);
        Check.True(first != second);
        foreach (var member in f.Characters)
        {
            var receipts = f.Store.AssetsFor(member.Id).Receipts.Keys;
            Check.Equal(2, receipts.Count(key => key.StartsWith("direct-reward:prebakal:", StringComparison.Ordinal)));
        }
    }
}

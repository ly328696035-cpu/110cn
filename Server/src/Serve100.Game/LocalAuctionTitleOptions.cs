using System.Collections.Immutable;

namespace Serve100.Game;

public sealed record LocalAuctionTitleOptions(
    ImmutableDictionary<LocalTitleEnchantState,ImmutableArray<(byte Job,int Skill)>> Effects)
{
    // Client 110CN, 00C142B0. Title categories use display order, not job order.
    internal static byte CategoryJob(ushort category)
    {
        ReadOnlySpan<byte> jobs=[0,11,1,7,2,5,3,8,4,6,12,13,14,15,9,10,16];
        return jobs[category-12501];
    }
    public bool Matches(LocalAuctionQuery query,LocalTitleEnchantState state)
        =>Effects.TryGetValue(state,out var effects)
            &&effects.Any(e=>e.Job==query.TitleJob&&(query.TitleSkillId==0||e.Skill==query.TitleSkillId));
}

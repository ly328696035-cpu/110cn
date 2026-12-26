using System.Collections.Immutable;

namespace Serve100.Game;

public static class LocalAuctionCompassFilter
{
    public static bool Matches(ImmutableArray<ImmutableArray<byte>> groups,LocalWeiyangCompassState state)
    {
        var ids=state.BuffIds();
        Span<byte> candidates=stackalloc byte[groups.Length];
        candidates.Clear();
        for(int i=0;i<groups.Length;i++)
            for(int j=0;j<ids.Length;j++)
                if(ids[j]!=0&&groups[i].Contains(ids[j]))candidates[i]|=(byte)(1<<j);
        return LocalAuctionSlots.Matches(candidates);
    }
}

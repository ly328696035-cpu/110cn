using System.Collections.Immutable;

namespace Serve100.Game;

public readonly record struct LocalAuctionEpicSelector(ushort OptionId,ushort Mode,int Minimum);
public readonly record struct LocalAuctionEpicValue(int Damage,int Buff);
public sealed record LocalAuctionEpicOptions(ImmutableDictionary<ushort,LocalAuctionEpicValue> Values)
{
    public bool Matches(ImmutableArray<LocalAuctionEpicSelector> selectors,LocalEpic110OptionState state)
    {
        Span<byte> candidates=stackalloc byte[selectors.Length];
        candidates.Clear();
        for(int slot=0;slot<6;slot++)
        {
            ushort id=state.GetOption(slot);
            if(id==0||!Values.TryGetValue(id,out var value))continue;
            for(int index=0;index<selectors.Length;index++)
            {
                var selector=selectors[index];
                if(selector.OptionId!=0&&selector.OptionId!=id)continue;
                if(selector.Mode==0&&value.Damage<selector.Minimum||selector.Mode==1&&value.Buff<selector.Minimum)continue;
                candidates[index]|=(byte)(1<<slot);
            }
        }
        return LocalAuctionSlots.Matches(candidates);
    }
}

internal static class LocalAuctionSlots
{
    // Require one distinct physical slot per row. Reassign broad matches when
    // a narrower row needs a previously occupied slot.
    public static bool Matches(ReadOnlySpan<byte> candidates)
    {
        Span<int> assigned=stackalloc int[8];
        assigned.Fill(-1);
        for(int row=0;row<candidates.Length;row++)
        {
            int visited=0;
            if(!Assign(row,candidates,assigned,ref visited))return false;
        }
        return true;
    }

    private static bool Assign(int row,ReadOnlySpan<byte> candidates,Span<int> slots,ref int visited)
    {
        for(int j=0;j<slots.Length;j++)
        {
            if((candidates[row]&(1<<j))==0||(visited&(1<<j))!=0)continue;
            visited|=1<<j;
            if(slots[j]<0||Assign(slots[j],candidates,slots,ref visited))
            {
                slots[j]=row;
                return true;
            }
        }
        return false;
    }
}

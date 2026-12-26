using System.Collections.Immutable;

namespace Serve100.Game;

public static class LocalAuctionCompassFilter
{
    // Each selected effect needs its own physical affix. Alternatives overlap,
    // so the first matching slot is not necessarily a valid final assignment.
    public static bool Matches(ImmutableArray<ImmutableArray<byte>> groups,LocalWeiyangCompassState state)
    {
        var ids=state.BuffIds();
        Span<int> assigned=stackalloc int[8];
        assigned.Fill(-1);
        for(int i=0;i<groups.Length;i++)
        {
            int visited=0;
            if(!Assign(i,assigned,ref visited))return false;
        }
        return true;

        bool Assign(int group,Span<int> slots,ref int visited)
        {
            for(int j=0;j<ids.Length;j++)
            {
                if(ids[j]==0||(visited&(1<<j))!=0||!groups[group].Contains(ids[j]))continue;
                visited|=1<<j;
                if(slots[j]<0||Assign(slots[j],slots,ref visited))
                {
                    slots[j]=group;
                    return true;
                }
            }
            return false;
        }
    }
}

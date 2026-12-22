using System.Collections.Immutable;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

internal sealed partial class TownRouteCatalog
{
    private sealed record AlfheimPassage(RoomDoor Door, RoomDoor Lane, int StreetBottom)
    {
        public bool Contains(int x, int y) =>
            x >= Door.X && x < Door.X + (long)Door.Width &&
            (y >= Door.Y && y < Door.Y + (long)Door.Height ||
             x >= Lane.X && x < Lane.X + (long)Lane.Width && y >= StreetBottom - 2 && y <= StreetBottom);
    }

    private static AlfheimPassage? ReadAlfheimPassage(RoomDoor door, ImmutableArray<RoomDoor> regions)
    {
        static bool Requires3223(RoomDoor region) => region.Permission is
            { Blocked: false, All: [3223], Any: [], Except: [] };
        if (!Requires3223(door)) return null;
        var lanes = regions.Where(Requires3223).ToArray();
        if (lanes.Length != 1) return null;
        var lane = lanes[0];
        if (lane.X < door.X || lane.X + (long)lane.Width > door.X + (long)door.Width
            || lane.Y >= door.Y || lane.Y + (long)lane.Height < door.Y) return null;

        // 未完成 3223 时，客户端会停在普通街道下沿。只取与任务走道相交的最后三个像素。
        var bottoms = regions.Where(r => r.Permission.Unconditional && r.Permission.Level == 0
                && r.Contains(lane.X, lane.Y) && r.X + (long)r.Width >= lane.X + (long)lane.Width)
            .Select(r => r.Y + (long)r.Height).Distinct().ToArray();
        if (bottoms.Length != 1 || bottoms[0] < lane.Y + 2L || bottoms[0] >= door.Y) return null;
        return new(door, lane, (int)bottoms[0]);
    }

    public LocalTownPoint? ResolveClient110AlfheimEntrance(LocalCharacter character, LocalTownPoint approach)
    {
        if (character is not { Town: 39, Area: 0, Level: >= 30 and <= 37 }
            || approach is not { Town: 39, Area: 0, Direction: <= 7 }
            || character.Gameplay.Quests.Cleared.GetValueOrDefault((ushort)3223) != 0)
            return null;
        var snapshot = Current();
        if (!snapshot.Areas.TryGetValue(new(39, 0), out var street)) return null;
        foreach (string path in EffectiveMaps(snapshot, street, character))
        {
            if (!snapshot.Maps.TryGetValue(path, out var map) || map.Alfheim is not { } passage
                || !passage.Contains(approach.X, approach.Y)
                || !passage.Door.Allows(character.Level, character, RelaxedClient110QuestGates))
                return null;
        }
        // 41/3 北侧可走区域内，避开返回赫顿玛尔的 272,25,80,30 门框。
        return ResolveTransition(character, approach, new(41, 3, 312, 90, 5));
    }
}

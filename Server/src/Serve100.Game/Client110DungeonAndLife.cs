using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace Serve100.Game;

public sealed record Client110DnlBuilding(
    uint BuildingId,
    uint PosX,
    uint PosY,
    uint Level = 1,
    uint Field10 = 0,
    uint Field14 = 0,
    byte IsStored = 0);

public sealed record Client110DnlDecoration(
    uint DecoId,
    uint PosX,
    uint PosY,
    uint ExtraParam = 0);

public sealed record Client110FarmSeed(uint SeedId, uint Seconds, uint Yield, uint ProductId, uint PlayPoints, uint Extra);

public sealed record Client110DnlPlot(byte PlotIndex, byte CropId, byte SubState = 0);

public sealed record Client110DungeonAndLifeState
{
    public static readonly Client110DungeonAndLifeState Empty = new();

    public uint FarmScore { get; init; }
    public uint AppearanceSlot0 { get; init; }
    public uint AppearanceSlot1 { get; init; }
    public uint AppearanceSlot2 { get; init; }
    public ImmutableArray<Client110DnlBuilding> Buildings { get; init; } = [];
    public ImmutableArray<Client110DnlDecoration> Decorations { get; init; } = [];
    public ImmutableArray<byte> RemovedTrees { get; init; } = [];
    public byte FieldLevel { get; init; }
    public ImmutableArray<Client110DnlPlot> Plots { get; init; } = [];
    public uint FieldAttr34 { get; init; }
    public uint FarmGold { get; init; }
    public uint PlayPoint { get; init; }
    public int FarmDay { get; init; }
    public bool TutorialSeedGranted { get; init; }
    public ImmutableArray<Client110FarmCrop> Crops { get; init; } = [];
}

public interface IClient110DungeonAndLifeStore
{
    Task<Client110DungeonAndLifeState> ReadAsync(string account, CancellationToken token);
    Task<bool> TryMutateAsync(
        LocalAccountSnapshot account,
        Func<Client110DungeonAndLifeState, Client110DungeonAndLifeState?> mutate,
        CancellationToken token);
}

public sealed class InMemoryClient110DungeonAndLifeStore : IClient110DungeonAndLifeStore
{
    private readonly ConcurrentDictionary<string, Client110DungeonAndLifeState> _states = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public Task<Client110DungeonAndLifeState> ReadAsync(string account, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(_states.GetValueOrDefault(account, Client110DungeonAndLifeState.Empty));
    }

    public Task<bool> TryMutateAsync(
        LocalAccountSnapshot account,
        Func<Client110DungeonAndLifeState, Client110DungeonAndLifeState?> mutate,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var current = _states.GetValueOrDefault(account.Account, Client110DungeonAndLifeState.Empty);
            var next = mutate(current);
            if (next is not null && !ReferenceEquals(current, next))
                _states[account.Account] = next;
            return Task.FromResult(next is not null);
        }
    }
}

public static class Client110DungeonAndLifeRules
{
    public const int MaxBuildings = 64;
    public const int MaxDecorations = 256;
    public const uint UnchangedAppearanceSlot = 0xFFFFu;

    public static Client110DungeonAndLifeState? TryApplyBuild(
        Client110DungeonAndLifeState state,
        uint action,
        byte buildCategory,
        uint slot0Id,
        uint slot1Id,
        uint slot2Id,
        uint objectId,
        uint posX,
        uint posY,
        uint oldPosX,
        uint oldPosY,
        out byte isUpgradeFlag)
    {
        isUpgradeFlag = 0;
        if (action is < 1 or > 4 || buildCategory is < 1 or > 3)
            return null;

        if (buildCategory == 1)
        {
            var next = state with
            {
                AppearanceSlot0 = slot0Id == UnchangedAppearanceSlot ? state.AppearanceSlot0 : slot0Id,
                AppearanceSlot1 = slot1Id == UnchangedAppearanceSlot ? state.AppearanceSlot1 : slot1Id,
                AppearanceSlot2 = slot2Id == UnchangedAppearanceSlot ? state.AppearanceSlot2 : slot2Id
            };
            return next;
        }

        // C1921 identifies a placed instance by type and coordinates. Stored items
        // have no active position. Never substitute another instance of the same type.
        if (buildCategory == 2)
        {
            var list = state.Buildings.IsDefault ? [] : state.Buildings.ToList();
            int At(uint x, uint y) => Position(list, b =>
                b.BuildingId == objectId && b.IsStored == 0 && b.PosX == x && b.PosY == y);
            int target = At(posX, posY);
            // A crop belongs to the field ID, not its coordinates. Moving it is safe.
            if (action == 3 && !state.Crops.IsDefaultOrEmpty && state.Crops.Any(c => c.FieldId == objectId))
                return null;
            if (target == Ambiguous) return null;
            switch (action)
            {
                case 1 or 4:
                    if (target >= 0) return state;
                    if (Client110FarmRules.IsField(objectId) && list.Any(b => b.BuildingId == objectId && b.IsStored == 0))
                        return null;
                    int stored = list.FindIndex(b => b.BuildingId == objectId && b.IsStored != 0);
                    if (stored >= 0)
                        list[stored] = list[stored] with { PosX = posX, PosY = posY, IsStored = 0 };
                    else if (list.Count < MaxBuildings)
                        list.Add(new(objectId, posX, posY));
                    else
                        return null;
                    break;
                case 2 when oldPosX == 0 && oldPosY == 0:
                    if (target < 0 || list[target].Level == uint.MaxValue) return null;
                    list[target] = list[target] with { Level = list[target].Level + 1 };
                    isUpgradeFlag = 1;
                    break;
                case 2:
                    int source = At(oldPosX, oldPosY);
                    if (source < 0 || (target >= 0 && target != source)) return null;
                    if (target == source) return state;
                    list[source] = list[source] with { PosX = posX, PosY = posY };
                    break;
                case 3:
                    if (target < 0) return null;
                    list.RemoveAt(target);
                    break;
            }
            return state with { Buildings = [.. list] };
        }

        var decorations = state.Decorations.IsDefault ? [] : state.Decorations.ToList();
        int DecoAt(uint x, uint y) => Position(decorations, d =>
            d.DecoId == objectId && d.PosX == x && d.PosY == y);
        int destination = DecoAt(posX, posY);
        if (destination == Ambiguous) return null;
        switch (action)
        {
            case 1 or 4:
                if (destination >= 0) return state;
                if (decorations.Count >= MaxDecorations) return null;
                decorations.Add(new(objectId, posX, posY));
                break;
            case 2:
                int origin = DecoAt(oldPosX, oldPosY);
                if (origin < 0 || (destination >= 0 && destination != origin)) return null;
                if (origin == destination) return state;
                decorations[origin] = decorations[origin] with { PosX = posX, PosY = posY };
                break;
            case 3:
                if (destination < 0) return null;
                decorations.RemoveAt(destination);
                break;
        }
        return state with { Decorations = [.. decorations] };
    }

    // Old saves may already have coincident instances. Do not guess which one to edit.
    private const int Ambiguous = -2;
    private static int Position<T>(List<T> list, Predicate<T> matches)
    {
        int first = list.FindIndex(matches);
        return first >= 0 && list.FindIndex(first + 1, matches) >= 0 ? Ambiguous : first;
    }

    public static Client110DungeonAndLifeState? TryApplyRemoveTree(Client110DungeonAndLifeState state, byte treeObjectId)
    {
        var trees = state.RemovedTrees.IsDefault ? ImmutableArray<byte>.Empty : state.RemovedTrees;
        if (trees.Contains(treeObjectId))
            return state;
        if (trees.Length >= byte.MaxValue) return null; // N2089 carries a byte count.
        return state with { RemovedTrees = trees.Add(treeObjectId).Sort() };
    }
}

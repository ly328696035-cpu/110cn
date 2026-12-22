using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static class Client110WorldDungeonTests
{
    public static IEnumerable<(string, Func<Task>)> FullCases()
    {
        if (Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is { Length: > 0 } pvf
            && Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is { Length: > 0 } profile)
            yield return ("110CN world access C15 and C16 separate normal, story and accelerated dungeons without mainline",
                () => Verify(pvf, profile));
    }

    private sealed record Entrance(ushort Town, ushort Area, int Gate, byte Level, byte FirstLevel,
        uint[] Ordinary, uint Story, uint Stage);

    private static async Task Verify(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var catalog = new LocalDungeonCatalog(provider, quests);
        var towns = new LocalTownRoutes(provider) { RelaxedClient110QuestGates = true };
        towns.Prepare();

        // The character is already at the entrance. Visibility and travel do not grant a quest maze.
        Entrance[] entrances =
        [
            new(40, 4, 4, 25, 22, [21, 22, 24], 100003313, 9511),
            new(41, 2, 11, 30, 29, [31, 32, 150], 7144, 9513),
            new(42, 3, 5, 38, 37, [152, 153, 154], 33, 9533),
            new(39, 5, 7, 43, 42, [61], 242, 9561)
        ];
        foreach (var point in entrances)
        {
            Check.True(towns.DungeonGate(point.Town, point.Area) == point.Gate);
            var actor = Character(point.Town, point.Area, point.Level);
            var below = actor with { Level = (byte)(point.FirstLevel - 1) };
            Check.True(!catalog.AvailableForCharacter(point.Gate, below).Contains(point.Ordinary[0]));
            Check.True(catalog.GetForCharacter(point.Gate, point.Ordinary[0], below, 0, [], 0) is null);
            var normal = catalog.AvailableForCharacter(point.Gate, actor);
            Check.True(normal.ToHashSet().SetEquals(point.Ordinary), $"Unexpected ordinary list at gate {point.Gate}");
            foreach (var id in point.Ordinary)
                Check.True(catalog.GetForCharacter(point.Gate, id, actor, 0, [], 0) is
                    { QuestConnections.IsEmpty: true, DisableExperience: false, Client110LevelAccelerationExperience: 0 });

            await Enter(point, actor, designated: true);
            await Enter(point, actor with { Level = 100 }, designated: false);
        }

        // Above the four early regions, check every remaining growth level against the physical
        // town entrance, including the return to Destroyed Castle at level 104.
        (byte Last, ushort Town, ushort Area)[] route =
        [
            (29,40,4), (37,41,2), (42,42,3), (50,39,5), (55,43,1), (63,6,1), (68,9,1),
            (74,12,0), (77,14,2), (78,20,2), (80,22,2), (82,22,4), (84,30,2), (87,54,2),
            (91,35,2), (94,6,5), (98,80,1), (99,38,5), (100,80,3), (101,97,0), (102,143,0),
            (103,137,1), (104,22,2), (108,156,1), (109,166,1)
        ];
        for (byte level = 25; level < 110; level++)
        {
            var (_, town, area) = route.First(row => level <= row.Last);
            int gate = towns.DungeonGate(town, area) ?? throw new InvalidDataException($"Missing gate at {town}:{area}");
            var plain = Character(town, area, level);
            var active = plain with { Client110LevelAcceleration = true };
            var extra = catalog.AvailableForCharacter(gate, active).Except(catalog.AvailableForCharacter(gate, plain)).ToArray();
            Check.True(extra.Length > 0, $"No growth dungeon at level {level}, gate {gate}");
            foreach (uint id in extra)
            {
                Check.True(catalog.GetForCharacter(gate, id, active, 0, [], 2) is
                    { Client110LevelAccelerationExperience: > 0, QuestConnections.IsEmpty: true });
                Check.True(catalog.GetForCharacter(gate, id, plain, 0, [], 2) is null);
            }
        }

        async Task Enter(Entrance point, LocalCharacter actor, bool designated)
        {
            var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, Guid.NewGuid(), 1,
                LocalEntryPhase.TownReady, [actor], actor);
            var assets = new LocalAssetsSnapshot(account.OwnerGuid, account.Epoch, actor.Id, actor.Revision, []);
            var store = new Client110BakalRaidTests.InMemoryBakalMailStore();
            store.Seed(account, assets);
            var executor = new LocalDungeonExecutor(store, towns, catalog, new FoundationExecutor(), store, quests);
            var roster = new Client110AccelerationRoster(account.Account, account.OwnerGuid, account.Epoch,
                designated ? [actor.Id] : []);
            var run = LocalDungeonState.Empty;
            async Task<LocalDungeonOutcome> Execute(SessionCommand command, LocalDungeonStatus expected, bool stale = false)
            {
                var modules = ImmutableDictionary<Type, IModuleState>.Empty
                    .Add(typeof(LocalAccountSnapshot), account).Add(typeof(LocalAssetsSnapshot), assets)
                    .Add(typeof(LocalChannelState), new LocalChannelState(LocalChannelKind.Town, true))
                    .Add(typeof(LocalDungeonState), run)
                    .Add(typeof(Client110AccelerationRoster), stale ? roster with { Epoch = roster.Epoch + 1 } : roster);
                var effect = await executor.ExecuteAsync(command, new(account.OwnerGuid, new(true, 0, null, modules)), default);
                using var write = effect.Prepared;
                var result = (LocalDungeonOutcome)(write?.Success ?? effect).Outcome!;
                Check.True(result.Result == expected, $"Gate {point.Gate}, Lv{actor.Level}: expected {expected}, got {result.Result} {result.Reason}");
                Check.Equal(expected == LocalDungeonStatus.EntryStarted, write is not null);
                Check.True(write?.Commit() is null);
                return result;
            }

            var target = point.Ordinary[0];
            await Execute(new LocalDungeonSelectCommand(point.Story) { Client110Native = true }, LocalDungeonStatus.Rejected);
            run = (await Execute(new LocalDungeonSelectCommand(0) { Client110Native = true }, LocalDungeonStatus.SelectorOpened)).Run;
            Check.True(run.Gate == point.Gate && run.Permissions.Contains(target) && !run.Permissions.Contains(point.Story));
            Check.Equal(designated, run.Permissions.Contains(point.Stage));
            await Execute(new LocalDungeonEnterCommand(point.Story, true, 0), LocalDungeonStatus.Rejected);
            await Execute(new LocalDungeonEnterCommand(point.Stage, true, 0) { Difficulty = 2 },
                LocalDungeonStatus.Rejected, stale: designated);
            await Execute(new LocalDungeonSelectCommand(target) { Client110Native = true }, LocalDungeonStatus.SelectorAcknowledged);
            var entered = await Execute(new LocalDungeonEnterCommand(target, true, 0), LocalDungeonStatus.EntryStarted);
            Check.True(entered.Run.Definition is { QuestConnections.IsEmpty: true, Difficulty: 0 } definition && definition.Id == target);
            Check.True(store.Account.Selected is { Client110LevelAcceleration: false, Gameplay.Quests.Active.IsEmpty: true,
                Gameplay.Quests.Cleared.IsEmpty: true });
        }
    }

    private static LocalCharacter Character(ushort town, ushort area, byte level)
    {
        var template = new LocalEntryTests.SyntheticTemplates().Get(0)!;
        return new LocalCharacter(7, 0, "Runner", 0, level, 1, 1, template.Stats, town, area, 130, 315, 5, 0, template.SourceHash)
        {
            Gameplay = new([], new(0, 13, 0, 0, 156, 156, LocalProgressionRules.DayKey(DateTimeOffset.UtcNow), 100, 80),
                LocalQuestState.Empty, true)
        };
    }
}

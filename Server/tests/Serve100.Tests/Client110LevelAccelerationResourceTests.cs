using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;

namespace Serve100.Tests;

internal static class Client110LevelAccelerationResourceTests
{
    public static IEnumerable<(string, Func<Task>)> Cases(bool full)
    {
        yield return ("110CN level acceleration rejects conflicting or incomplete stage tables", Tables);
        if (full && Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is { Length: > 0 } pvf
            && Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is { Length: > 0 } profile)
            yield return ("110CN level acceleration actual PVF gates, stage eligibility and single-charge entry",
                () => Resources(pvf, profile));
    }

    private static Task Tables()
    {
        const string script = """
            [accel version]
            1
            [max level limit]
            110
            [dungeon list by level]
            1 9501 2 9501 78 9505 78 9506
            [/dungeon list by level]
            [dungeon clear exp]
            9501 5066 9505 24788362 9506 24788362 9581 0
            [/dungeon clear exp]
            """;
        var stages = LocalDungeonCatalog.ReadLevelAccelerationStages(script);
        Check.Equal(3, stages.Count);
        Check.True(stages[9501].Levels.SetEquals([1, 2]) && stages[9501].Experience == 5066);
        Check.True(stages[9505].Levels.SetEquals([78]) && stages[9506].Levels.SetEquals([78]));
        foreach (var (from, to) in new (string, string)[]
        {
            ("2 9501", "1 9501"), ("2 9501", "110 9501"), ("2 9501", "2 9581"),
            ("2 9501", "2 9999"), ("2 9501", "2"), ("2 9501", "2 -9501"),
            ("9501 5066", "9501 5066 9501 1000"), ("9501 5066", "9501 4294967296"),
            ("[/dungeon clear exp]", "")
        })
            Check.Throws<InvalidDataException>(() => LocalDungeonCatalog.ReadLevelAccelerationStages(
                script.Replace(from, to, StringComparison.Ordinal)));
        return Task.CompletedTask;
    }

    private static async Task Resources(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var catalog = new LocalDungeonCatalog(provider, quests);
        var towns = new LocalTownRoutes(provider) { RelaxedClient110QuestGates = true };
        towns.Prepare();
        var stages = catalog.PreparedDefinitions().Where(d => d.Client110LevelAccelerationExperience != 0)
            .ToDictionary(d => d.Id);
        Check.Equal(61, stages.Count);
        Check.True(stages.Values.All(d => d is
            { Difficulty: 2, EntryFatigueCost: 2, RoomFatigueCost: 0, DisableClearReward: true, DisableExperience: true,
              UsesOrdinaryRewards: false, AllowsOrdinaryMonsterDrops: false }
            && d.QuestConnections.IsEmpty));
        foreach (var definition in stages.Values)
        {
            var origin = definition.Start;
            if (definition.Id == 100003428)
            {
                // 焚烬龙焰最后从 (2,1) 传送至 (0,3)，Boss 房没有相邻的双向门。
                var source = definition.Rooms.Single(room => room is { X: 2, Y: 1 });
                Check.True(LocalDungeonNavigation.CanReachBossByGates(definition with { BossX = 2, BossY = 1 }, origin));
                var state = LocalDungeonState.Empty with { Definition = definition, Room = source };
                Check.Throws<InvalidDataException>(() => LocalDungeonNavigation.Destination(state, 0, 3));
                state = state with { ClearedRooms = state.ClearedRooms.Add((source.X, source.Y)) };
                origin = LocalDungeonNavigation.Destination(state, 0, 3);
                Check.Equal(100010085u, origin.MapId);
            }
            Check.True(LocalDungeonNavigation.CanReachBossByGates(definition, origin), $"Unreachable boss in {definition.Id}");
        }
        Check.Equal(5066u, stages[9501].Client110LevelAccelerationExperience);
        Check.Equal(1400000000u, stages[100003426].Client110LevelAccelerationExperience);
        Check.Equal(1140000000u, stages[100003429].Client110LevelAccelerationExperience);

        // 每张图必须可从真实城镇区域到达，不能用没有城镇入口的旧 worldmap 代替。
        (ushort Town, ushort Area)[] entrances =
        [
            (38,2), (40,7), (40,4), (41,2), (42,3), (39,5), (43,1), (6,1), (9,1),
            (12,0), (14,2), (20,2), (22,2), (22,4), (30,2), (54,2), (35,2), (6,5),
            (80,1), (38,5), (85,2), (97,0), (143,0), (137,1), (156,1), (166,1)
        ];
        var gates = entrances.Select(point => towns.DungeonGate(point.Town, point.Area)!.Value).ToArray();
        var ordinary = new LocalCharacter(7, 0, "Test", 0, 1, 1, 1,
            new(ImmutableDictionary<string, long>.Empty), 38, 2, 1085, 249, 5, 0, new string('A', 64))
            { Gameplay = LocalGameplayProfile.Empty with { Initialized = true } };
        var active = ordinary with { Client110LevelAcceleration = true };
        Check.True(!JsonSerializer.Serialize(active).Contains(nameof(LocalCharacter.Client110LevelAcceleration), StringComparison.Ordinal));
        Check.True(catalog.AvailableForCharacter(2, ordinary).Contains(3u));
        Check.True(!catalog.Available(2, 110).Contains(9501u) && catalog.Get(2, 9501, 110) is null);
        Check.True(catalog.GetForCharacter(2, 9501, active with { Gameplay = LocalGameplayProfile.Empty }, 0, [], 2) is null);
        Check.True(catalog.GetForCharacter(2, 9501, active, 0, [], 1) is null);
        Check.True(catalog.GetForCharacter(2, 9501, active, 0, [], 2, 0, 1) is null);
        Check.True(catalog.GetForCharacter(2, 9501, active, 3146, [3146], 2) is null);
        Check.True(catalog.GetForCharacter(185, 9501, active, 0, [], 2) is null);
        Check.True(catalog.GetForCharacter(2, 9501, active with { Level = 5 }, 0, [], 2) is null);
        Check.True(catalog.GetForCharacter(2, 9507, active with { Level = 4 }, 0, [], 2) is null);
        Check.True(catalog.GetForCharacter(2, 9507, active with { Level = 5 }, 0, [], 2)?.Id == 9507);

        var reached = new HashSet<uint>();
        for (byte level = 1; level <= 110; level++)
        {
            var selected = active with { Level = level };
            var other = ordinary with { Level = level };
            var offered = new HashSet<uint>();
            foreach (int gate in gates)
            {
                var normal = catalog.AvailableForCharacter(gate, other);
                var available = catalog.AvailableForCharacter(gate, selected);
                Check.True(normal.SequenceEqual(available.Where(id => !stages.ContainsKey(id))));
                foreach (uint id in available.Where(stages.ContainsKey))
                {
                    Check.True(catalog.MinimumEntryLevel(gate, id, other) is null);
                    Check.True(catalog.GetForCharacter(gate, id, other, 0, [], 2) is null);
                    Check.True(catalog.GetForCharacter(gate, id, selected, 0, [], 2) == stages[id]);
                    Check.True(stages[id].MinimumLevel <= level);
                    offered.Add(id);
                    reached.Add(id);
                }
            }
            Check.Equal(level switch { 78 or 80 or 82 or 83 or 84 or 85 or 86 or 87 => 2, 110 => 0, _ => 1 }, offered.Count);
        }
        Check.True(reached.SetEquals(stages.Keys));
        await Admission(towns, catalog, quests);
    }

    private static async Task Admission(LocalTownRoutes towns, LocalDungeonCatalog catalog, LocalQuestCatalog quests)
    {
        var store = new SqliteStateStore(Path.Combine(Program.Work, "level-acc-" + Guid.NewGuid().ToString("N") + ".db"));
        await store.InitializeLocalEntryAsync(default);
        LocalAccountSnapshot account;
        using (var write = await store.PrepareLoginAsync(Guid.NewGuid(), default)) { write.Commit(); account = write.Proposed; }
        using (var write = await store.PrepareSaveAsync(account, account with { Phase = LocalEntryPhase.CharacterList }, false, default))
        { write.Commit(); account = write.Proposed; }
        var template = new LocalEntryTests.SyntheticTemplates().Get(0)! with
        {
            Gameplay = new([], LocalProgressionState.Empty with { Hp = 100, Mp = 80 }, LocalQuestState.Empty, true)
        };
        using (var write = await store.PrepareCreateAsync(account, "BLADE", template, 1, default))
        { write.Commit(); account = write.Proposed; }
        using (var write = await store.PrepareSaveAsync(account,
            account with { Phase = LocalEntryPhase.TownReady, Selected = account.Characters.Single() }, false, default))
        { write.Commit(); account = write.Proposed; }
        var start = account.Selected! with { Town = 38, Area = 2, X = 1085, Y = 249, Revision = account.Selected!.Revision + 1 };
        using (var write = await store.PrepareSaveAsync(account, account with { Selected = start, Characters = [start] }, false, default))
        { write.Commit(); account = write.Proposed; }
        var assets = await store.ReadAssetsAsync(account, default);
        var executor = new LocalDungeonExecutor(store, towns, catalog, new FoundationExecutor(), store, quests);
        var run = LocalDungeonState.Empty;
        var roster = new Client110AccelerationRoster(account.Account, account.OwnerGuid, account.Epoch, [start.Id]);
        async Task<LocalDungeonOutcome> Execute(SessionCommand request, Client110AccelerationRoster? designation, LocalDungeonStatus status)
        {
            var modules = ImmutableDictionary<Type, IModuleState>.Empty.Add(typeof(LocalAccountSnapshot), account)
                .Add(typeof(LocalAssetsSnapshot), assets).Add(typeof(LocalDungeonState), run);
            if (designation is not null)
                modules = modules.Add(typeof(Client110AccelerationRoster), designation);
            CommandContext context = new(account.OwnerGuid, new(true, 0, null, modules));
            var effect = await executor.ExecuteAsync(request, context, default);
            using var prepared = effect.Prepared;
            var result = (LocalDungeonOutcome)(prepared?.Success ?? effect).Outcome!;
            Check.True(result.Result == status, $"Expected {status}, got {result.Result}: {result.Reason}");
            Check.True((prepared is not null) == (status == LocalDungeonStatus.EntryStarted));
            Check.True(prepared?.Commit() is null);
            return result;
        }

        var selector = new LocalDungeonSelectCommand(9501) { Client110Native = true };
        var entry = new LocalDungeonEnterCommand(9501, true, 0) { Difficulty = 2 };
        await Execute(selector, null, LocalDungeonStatus.Rejected);
        await Execute(selector, roster with { CharacterIds = [start.Id + 1u] }, LocalDungeonStatus.Rejected);
        run = (await Execute(selector, roster, LocalDungeonStatus.SelectorOpened)).Run;
        await Execute(entry, null, LocalDungeonStatus.Rejected);
        await Execute(entry, roster with { Epoch = roster.Epoch + 1 }, LocalDungeonStatus.Rejected);
        await Execute(entry, roster with { Owner = Guid.NewGuid() }, LocalDungeonStatus.Rejected);
        await Execute(entry with { Difficulty = 1 }, roster, LocalDungeonStatus.Rejected);
        var started = await Execute(entry, roster, LocalDungeonStatus.EntryStarted);
        run = started.Run;
        account = started.Account;
        assets = started.Assets!;
        Check.True(run.Definition is { Id: 9501, Start.MapId: 310307, Client110LevelAccelerationExperience: 5066 });
        Check.True(!LocalDungeonCheckpoint.Supports(run));
        var replay = await Execute(entry, roster, LocalDungeonStatus.EntryReplay);
        Check.Equal(run.RunId, replay.Run.RunId);
        var stored = await store.ReadLocalEntryAsync(account.OwnerGuid, account.Epoch, default);
        Check.Equal((ushort)154, stored.Selected!.Gameplay.Progression.Fatigue);
        Check.True(!stored.Selected.Client110LevelAcceleration);
    }
}

using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;

namespace Serve100.Tests;

internal static class Client110LevelAccelerationResourceTests
{
    public static IEnumerable<(string, Func<Task>)> Cases(bool full)
    {
        yield return ("110CN level acceleration rejects conflicting or incomplete stage tables", Tables);
        yield return ("110CN level acceleration accepts only one complete next dungeon link", Links);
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

    private static Task Links()
    {
        const string link = "[linked dungeon]\n[next]\n9512 0 2 \n[/next]\n[/linked dungeon]";
        static uint Read(string text) => LocalDungeonCatalog.ReadLevelAccelerationNextDungeon(9511, text);
        Check.Equal(0u, Read("[maze info]\n[escape hell]\n1"));
        Check.Equal(9512u, Read(link));
        Check.Equal(9512u, Read(link.ReplaceLineEndings("\r\n").Replace("0 2", "0 0", StringComparison.Ordinal)));
        foreach (string fields in new[] { "0 0 2", "9511 0 2", "-1 0 2", "4294967296 0 2",
                     "9512 0", "9512 0 2 3", "9512 1 2", "9512 0 1", "9512x 0 2" })
            Check.Throws<InvalidDataException>(() => Read(link.Replace("9512 0 2", fields, StringComparison.Ordinal)));
        foreach (string invalid in new[] { link + "\n" + link, "[next]\n9512 0 2\n[/next]",
                     link.Replace("[/next]", "", StringComparison.Ordinal),
                     link.Replace("[/linked dungeon]", "", StringComparison.Ordinal),
                     link.Replace("[/next]", "[/next]\n[next]\n9513 0 2\n[/next]", StringComparison.Ordinal) })
            Check.Throws<InvalidDataException>(() => Read(invalid));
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
        // 37 个原始链接中，9582/9583 走同门的零经验觉醒图，100003429 与来源图不共用入口。
        var expectedLinks = new Dictionary<uint, uint>
        {
            [9501] = 9507, [9507] = 9502, [9503] = 9504, [9511] = 9512, [9513] = 9514, [9533] = 9534,
            [9561] = 9562, [9562] = 9563, [9531] = 9532, [9572] = 9573, [9573] = 9574, [9524] = 9525,
            [9563] = 9582, [9554] = 9583,
            [9525] = 9526, [9551] = 9552, [9552] = 9553, [9553] = 9554, [9555] = 9556, [9505] = 9506,
            [9591] = 9592, [9592] = 9593, [9594] = 9557, [9557] = 9558, [9515] = 9516, [9516] = 9517,
            [9517] = 9508, [9535] = 9536, [9536] = 9537, [9537] = 9538, [9538] = 9539, [9539] = 9540,
            [100003016] = 100003017, [100003018] = 100003019, [100003426] = 100003427, [100003427] = 100003428
        };
        Check.Equal(36, stages.Values.Count(d => d.Client110LevelAccelerationNextDungeon != 0));
        foreach (var (id, stage) in stages)
            Check.Equal(expectedLinks.GetValueOrDefault(id), stage.Client110LevelAccelerationNextDungeon);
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
        foreach (var (gate, id, stage, level) in new (int Gate, uint Id, byte Stage, byte Level)[]
                 { (7, 9582, 1, 51), (17, 9583, 2, 75) })
        {
            var visitor = active with { Level = level, Gameplay = active.Gameplay with
                { Progression = active.Gameplay.Progression with { GrowType = (byte)(((stage - 1) << 4) | 4) } } };
            var definition = catalog.GetForCharacter(gate, id, visitor, 0, [], 2);
            Check.True(definition is { DisableDrops: true, DisableExperience: true, DisableClearReward: true,
                UsesOrdinaryRewards: false, MaximumPartyMembers: 1, EntryFatigueCost: 0, RoomFatigueCost: 0,
                Client110LevelAccelerationExperience: 0, QuestConnections.IsEmpty: true }
                && definition.Client110AccelerationAwakening == stage
                && LocalDungeonNavigation.CanReachBossByGates(definition, definition.Start));
            Check.True(catalog.AvailableForCharacter(gate, visitor).Contains(id));
            Check.True(catalog.GetForCharacter(gate, id, visitor, 0, [], 1) is null);
            Check.True(catalog.GetForCharacter(gate, id, visitor, 3362, [3362], 2) is null);
            Check.True(catalog.GetForCharacter(gate + 1, id, visitor, 0, [], 2) is null);
            foreach (var denied in new[]
            {
                visitor with { Client110LevelAcceleration = false }, visitor with { Level = (byte)(level - 1) },
                visitor with { Gameplay = visitor.Gameplay with { Progression = visitor.Gameplay.Progression with
                    { GrowType = (byte)((stage << 4) | 4) } } }, visitor with { Gameplay = LocalGameplayProfile.Empty }
            })
            {
                Check.True(!catalog.AvailableForCharacter(gate, denied).Contains(id));
                Check.True(catalog.GetForCharacter(gate, id, denied, 0, [], 2) is null);
            }
        }
        var rotus = stages[9511].Client110LevelAccelerationNextDungeon;
        int behemoth = towns.DungeonGate(40, 4)!.Value;
        foreach (byte level in new byte[] { 27, 28, 29, 30 })
        {
            var atGate = active with { Town = 40, Area = 4, Level = level };
            Check.Equal(level is 28 or 29, catalog.GetForCharacter(behemoth, rotus, atGate, 0, [], 2)?.Id == rotus);
            Check.True(catalog.GetForCharacter(behemoth, rotus, atGate with { Client110LevelAcceleration = false }, 0, [], 2) is null);
        }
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
        await Admission(towns, catalog, quests, false);
        await Admission(towns, catalog, quests, true);
        await Admission(towns, catalog, quests, true, partialStory: true);
    }

    private static async Task Admission(LocalTownRoutes towns, LocalDungeonCatalog catalog, LocalQuestCatalog quests, bool harbor, bool partialStory = false)
    {
        var path = Path.Combine(Program.Work, "level-acc-" + Guid.NewGuid().ToString("N") + ".db");
        var store = new SqliteStateStore(path);
        await store.InitializeLocalEntryAsync(default);
        LocalAccountSnapshot account;
        using (var write = await store.PrepareLoginAsync(Guid.NewGuid(), default)) { write.Commit(); account = write.Proposed; }
        using (var write = await store.PrepareSaveAsync(account, account with { Phase = LocalEntryPhase.CharacterList }, false, default))
        { write.Commit(); account = write.Proposed; }
        var story = partialStory
            ? LocalQuestState.Empty with { Cleared = new ushort[] { 3156, 3160 }.ToImmutableDictionary(id => id, _ => (byte)2) }
            : LocalQuestState.Empty;
        var template = new LocalEntryTests.SyntheticTemplates().Get(0)! with
        {
            Gameplay = new([], LocalProgressionState.Empty with { Hp = 100, Mp = 80 }, story, true)
        };
        using (var write = await store.PrepareCreateAsync(account, "BLADE", template, 1, default))
        { write.Commit(); account = write.Proposed; }
        using (var write = await store.PrepareSaveAsync(account,
            account with { Phase = LocalEntryPhase.TownReady, Selected = account.Characters.Single() }, false, default))
        { write.Commit(); account = write.Proposed; }
        if (harbor)
        {
            // Town saves persist movement only. Seed the level in this fixture before loading the character.
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
            db.Open();
            using var seed = db.CreateCommand();
            seed.CommandText = "UPDATE local_entry_characters SET level=26 WHERE id=@id";
            seed.Parameters.AddWithValue("@id", account.Selected!.Id);
            Check.Equal(1, seed.ExecuteNonQuery());
            account = await store.ReadLocalEntryAsync(account.OwnerGuid, account.Epoch, default);
            Check.True(account.Selected is { Level: 26 });
        }
        var start = account.Selected! with { Revision = account.Selected!.Revision + 1 };
        start = harbor ? start with { Town = 40, Area = 1, X = 1820, Y = 342 }
            : start with { Town = 38, Area = 2, X = 1085, Y = 249 };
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

        if (harbor)
        {
            var entryExecutor = new LocalEntryExecutor(store, new LocalEntryTests.SyntheticTemplates(), towns);
            var state = ImmutableDictionary<Type, IModuleState>.Empty.Add(typeof(LocalAccountSnapshot), account)
                .Add(typeof(Client110AccelerationRoster), roster)
                .Add(typeof(LocalChannelState), new LocalChannelState(LocalChannelKind.Town, true));
            var change = await entryExecutor.ExecuteAsync(new LocalPositionCommand(2022, 342, 5),
                new(account.OwnerGuid, new(true, 0, null, state)), default);
            Check.True(change.Prepared is not null, $"Harbor movement returned {(change.Outcome as LocalEntryOutcome)?.Status}");
            using var transfer = change.Prepared!;
            var moved = (LocalEntryOutcome)transfer.Success.Outcome!;
            Check.Equal(LocalEntryStatus.TownAreaChanged, moved.Status);
            Check.True(transfer.Commit() is null);
            account = await store.ReadLocalEntryAsync(account.OwnerGuid, account.Epoch, default);
            Check.Equal(new LocalTownPoint(40, 4, 130, 315, 5), LocalTownRules.Point(account.Selected!));
            var cleared = account.Selected!.Gameplay.Quests.Cleared;
            Check.True(!cleared.ContainsKey(3195));
            Check.True(cleared.Count == story.Cleared.Count && story.Cleared.All(pair => cleared[pair.Key] == pair.Value));
            assets = await store.ReadAssetsAsync(account, default);
        }
        uint dungeon = harbor ? 9511u : 9501u;
        var selector = new LocalDungeonSelectCommand(dungeon) { Client110Native = true };
        var entry = new LocalDungeonEnterCommand(dungeon, true, 0) { Difficulty = 2 };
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
        Check.Equal(dungeon, run.Definition!.Id);
        if (!harbor)
            Check.True(run.Definition is { Start.MapId: 310307, Client110LevelAccelerationExperience: 5066 });
        else
            Check.Equal(1378174u, run.Definition.Client110LevelAccelerationExperience);
        Check.True(!LocalDungeonCheckpoint.Supports(run));
        var replay = await Execute(entry, roster, LocalDungeonStatus.EntryReplay);
        Check.Equal(run.RunId, replay.Run.RunId);
        var stored = await store.ReadLocalEntryAsync(account.OwnerGuid, account.Epoch, default);
        Check.Equal((ushort)154, stored.Selected!.Gameplay.Progression.Fatigue);
        Check.True(!stored.Selected.Client110LevelAcceleration);
    }
}

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class Client110WorldProjectionTests
{
    public static IEnumerable<(string, Func<Task>)> FullCases()
    {
        yield return ("110CN world access refreshes designation and withdrawal without hiding accepting or active quests", Transitions);
        yield return ("110CN world access map levels, channel, phase and selection boundaries", Boundaries);
        yield return ("110CN Kronos Island from Slough after Anton and onwards to Metro Center", KronosIsland);
        yield return ("110CN Dark Order Lv100 after memory coffin reaches Chest Town gate 162 without changing the story", DarkOrder);
        yield return ("110CN final acceleration roads Lv101-109 and all eight stage selectors, entries and loads", FinalStages);
        yield return ("110CN Central Park and Harlem roads, Lv104 Kronos return and exits after leveling", LaterPassages);
        yield return ("110CN world access before designated level30 West Coast and Alfheim without mainline", () => Projection(30, true, false));
        yield return ("110CN world access before capsule level100 retains locations after reentry", () => Projection(100, false, true));
        yield return ("110CN world access before designated level110 keeps normal map without channel keys", () => Projection(110, true, false));
        yield return ("110CN world access before no designation high level stays on real story", () => Projection(110, false, false));
        yield return ("110CN world access before low level keeps later regions locked", () => Projection(13, true, false));
    }

    private sealed record Seed(params IModuleState[] States) : SessionCommand;
    private sealed record Loaded(ImmutableArray<IModuleState> StateChanges) : IModuleOutcome
    {
        public string Status => "Loaded";
    }
    private sealed class Executor(ICommandExecutor? inner = null) : ICommandExecutor
    {
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => command is Seed seed ? ValueTask.FromResult(new CommandEffect("Load", new Loaded(seed.States.ToImmutableArray())))
                : (inner ?? throw new InvalidOperationException()).ExecuteAsync(command, context, token);
    }

    private static async Task Transitions()
    {
        using var provider = new PvfResourceProvider(Environment.GetEnvironmentVariable("DNF110_PVF_PATH")!,
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")!, budgetPolicy: ResourceBudgetPolicy.Client110);
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var original = TownRouteCatalogTests.Character(30, 3145, 3146, 3147, 3148, 3149, 3150, 3151, 3154, 4873);
        var actor = original with { Gameplay = original.Gameplay with { Initialized = true } };
        await using var session = new GameSession(16, new Executor());
        var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 3, LocalEntryPhase.TownReady, [actor], actor);
        var assets = new LocalAssetsSnapshot(session.Id, account.Epoch, actor.Id, actor.Revision, []);
        var roster = new Client110AccelerationRoster(account.Account, session.Id, account.Epoch, [actor.Id]);
        var channel = new LocalChannelState(LocalChannelKind.Town, true);
        await session.SubmitAsync(new Seed(account, assets, channel), default);
        var sent = new List<WirePacket>();
        var context = new RouteContext(session, (raw, _) =>
        {
            sent.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        Check.True(LocalQuestsRules.AcceptanceIssue(actor, quests.Get(3155)!, quests) is null);
        foreach (bool designated in new[] { true, false })
        {
            sent.Clear();
            var before = session.Snapshot;
            await session.SubmitAsync(new Seed(designated ? roster : roster with { CharacterIds = [] }), default);
            await Client110WorldMapProjection.RefreshChangeAsync(before, context, 1, quests, true, default);
            Check.True(sent.Select(p => p.Opcode).SequenceEqual(new ushort[] { 561, 561, 21, 342 }));
            Check.Bytes(new byte[12], sent[0].Body);
            var ids = Client110QuestsCommerceModule.BuildClearedQuestIds(actor, true, quests, account, context);
            Check.Equal(designated, ids.Contains(3195u));
            Check.True(!ids.Contains(3155u) && Client110QuestsCommerceModule.BuildAvailableQuestIds(actor, quests).Contains((ushort)3155));
            Check.Bytes(Client110QuestPackets.ClearedQuests(ids), sent[^1].Body);
            Check.Bytes(sent[^1].Body, Client110DungeonModule.BuildClearedQuestsN342(actor, true, quests, context));
            var frames = new List<(byte Class, ushort Opcode, byte[] Body)>();
            Client110QuestsCommerceModule.AddQuests110(frames, actor, assets, quests, true, context: context);
            Check.Bytes(sent[^1].Body, frames.Single(f => f.Opcode == 342).Body);
            await Client110WorldMapProjection.RefreshChangeAsync(session.Snapshot, context, 2, quests, true, default);
            Check.Equal(4, sent.Count);
        }
    }

    private static async Task Boundaries()
    {
        using var provider = new PvfResourceProvider(Environment.GetEnvironmentVariable("DNF110_PVF_PATH")!,
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")!, budgetPolicy: ResourceBudgetPolicy.Client110);
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        await using var session = new GameSession(16, new Executor());
        var context = new RouteContext(session, (_, _) => ValueTask.CompletedTask, (_, _) => ValueTask.CompletedTask)
            { Client110Bridge = true };
        var town = new LocalChannelState(LocalChannelKind.Town, true);
        foreach (var (id, threshold) in new (ushort, byte)[] { (3156, 15), (3195, 22), (3223, 30), (3226, 30),
            (3248, 36), (3250, 37), (3332, 42), (3513, 50), (12126, 95), (13117, 103), (13436, 108), (21046, 109), (21194, 110) })
        {
            foreach (var level in new byte[] { (byte)(threshold - 1), threshold })
            {
                var original = TownRouteCatalogTests.Character(level);
                var actor = original with { Gameplay = original.Gameplay with { Initialized = true } };
                var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 2, LocalEntryPhase.TownReady, [actor], actor);
                var roster = new Client110AccelerationRoster(account.Account, session.Id, 2, [actor.Id]);
                await session.SubmitAsync(new Seed(account, roster, town), default);
                uint[] Flags() => Client110QuestsCommerceModule.BuildClearedQuestIds(actor, true, quests, account, context);
                Check.True(Flags().Contains((uint)id) == (level == threshold), $"Lv{level} Q{id}");
                Check.True(!Flags().Intersect(new uint[] { 3779, 4832, 5935, 12394, 12950, 12422 }).Any());
                Check.True(Flags().Contains(13748u) == (level is >= 105 and <= 108));
                Check.True(Flags().Contains(12384u) == (level is 100 or 101 or 102) && Flags().Contains(12881u) == (level == 102));
                await session.SubmitAsync(new Seed(new LocalChannelState(LocalChannelKind.SpecialLobby, true)), default);
                Check.True(!Flags().Contains((uint)id));
                await session.SubmitAsync(new Seed(town, roster with { Epoch = 1 }), default);
                Check.True(!Flags().Contains((uint)id));
            }
        }
        var existing = TownRouteCatalogTests.Character(110, 12154, 12950, 13595);
        var current = existing with { Gameplay = existing.Gameplay with { Initialized = true } };
        var real = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 4, LocalEntryPhase.TownReady, [current], current);
        await session.SubmitAsync(new Seed(real, new Client110AccelerationRoster(real.Account, session.Id, 4, [current.Id]), town), default);
        var result = Client110QuestsCommerceModule.BuildClearedQuestIds(current, true, quests, real, context);
        Check.True(result.Contains(12154u) && result.Contains(12950u) && result.Contains(13595u));
        Check.True(!result.Contains(3156u) && !result.Contains(3883u) && !result.Contains(13576u));
    }

    private static async Task KronosIsland()
    {
        using var provider = new PvfResourceProvider(Environment.GetEnvironmentVariable("DNF110_PVF_PATH")!,
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")!, budgetPolicy: ResourceBudgetPolicy.Client110);
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var routes = new LocalTownRoutes(provider);
        routes.Prepare();
        var store = new Client110BakalRaidTests.InMemoryBakalMailStore();
        var entry = new LocalEntryExecutor(store, new LocalEntryTests.SyntheticTemplates(), routes, quests);
        var dungeons = new LocalDungeonExecutor(store, routes, new LocalDungeonCatalog(provider, quests), entry, store, quests);
        await using var session = new GameSession(16, new Executor(dungeons));
        var context = new RouteContext(session, (_, _) => ValueTask.CompletedTask, (_, _) => ValueTask.CompletedTask)
            { Client110Bridge = true };
        var town = new LocalChannelState(LocalChannelKind.Town, true);
        var original = TownRouteCatalogTests.Character(79, 3155, 3156, 3160, 3168, 3169);
        var story = original.Gameplay.Quests;
        story = story with { Active = story.Active.Add(3170, new(quests.Get(3170)!.Hash, [1], [])) };
        var actor = original with { Town = 14, Area = 4, X = 791, Y = 269, Gameplay = original.Gameplay with
            { Initialized = true, Quests = story, Progression = new(0, 13, 0, 36, 55, 156,
                LocalProgressionRules.DayKey(DateTimeOffset.UtcNow), 100, 80) } };
        var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 2, LocalEntryPhase.TownReady, [actor], actor);
        var roster = new Client110AccelerationRoster(account.Account, session.Id, account.Epoch, [actor.Id]);
        async Task<uint[]> Flags(LocalCharacter current, Client110AccelerationRoster? designation = null, LocalChannelState? channel = null)
        {
            var selected = account with { Selected = current, Characters = [current] };
            await session.SubmitAsync(new Seed(selected, designation ?? roster, channel ?? town), default);
            var ids = Client110QuestsCommerceModule.BuildClearedQuestIds(current, true, quests, selected, context);
            Check.Bytes(Client110QuestPackets.ClearedQuests(ids), Client110DungeonModule.BuildClearedQuestsN342(current, true, quests, context));
            Check.True(ReferenceEquals(current.Gameplay.Quests, session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Quests));
            return ids;
        }

        LocalTownPoint airport = new(14, 4, 849, 198, 5), island = new(22, 1, 230, 239, 5);
        LocalTownPoint silent = new(22, 2, 120, 315, 5), crossroads = new(22, 3, 750, 410, 5);
        LocalTownPoint laboratory = new(22, 4, 120, 315, 5), metro = new(30, 1, 130, 330, 5);
        // Compare the two PVF road phases with a separate test character. Never give the server actor these flags.
        Check.True(!routes.AllowsTransition(TownRouteCatalogTests.Character(79, 3757), airport, island));
        Check.True(routes.DungeonGate(22, 2) == 326 && routes.DungeonGate(22, 4) == 42);
        foreach (byte level in new byte[] { 79, 80, 81, 82, 83 })
        {
            var current = actor with { Level = level };
            var ids = await Flags(current);
            Check.True(ids.Contains(3757u) && ids.Contains(3779u), $"Lv{level} needs Q3779 for Slough 14/4 to Kronos 22/1");
            Check.True(!ids.Intersect(new uint[] { 3170, 3778, 4869, 12950 }).Any());
            var view = TownRouteCatalogTests.Character(level, ids.Select(id => checked((ushort)id)).ToArray());
            Check.True(routes.AllowsTransition(view, airport, island) && routes.AllowsTransition(view, island, airport));
            if (level <= 80) Check.True(routes.AllowsTransition(view, island, silent));
            else Check.True(ids.Contains(3883u) && routes.AllowsTransition(view, island, crossroads)
                && routes.AllowsTransition(view, crossroads, laboratory));
            if (level == 83) Check.True(routes.AllowsTransition(view, laboratory, crossroads)
                && routes.AllowsTransition(view, crossroads, metro));
        }
        routes.RelaxedClient110QuestGates = true;
        var assets = new LocalAssetsSnapshot(session.Id, account.Epoch, actor.Id, actor.Revision, []);
        store.Seed(account, assets);
        await session.SubmitAsync(new Seed(account, assets, roster, town, LocalDungeonState.Empty));
        foreach (var destination in new[] { island, silent })
        {
            var from = store.Account.Selected!;
            var move = new LocalTownChangeCommand(destination.Town, (byte)destination.Area, destination.X, destination.Y,
                destination.Direction, from.Town, (byte)from.Area);
            Check.Equal("TownAreaChanged", (await session.SubmitAsync(move)).Status);
            Check.Equal(destination, LocalTownRules.Point(store.Account.Selected!));
        }
        Check.Equal("SelectorOpened", (await session.SubmitAsync(new LocalDungeonSelectCommand(9591) { Client110Native = true })).Status);
        Check.Equal("EntryStarted", (await session.SubmitAsync(new LocalDungeonEnterCommand(9591, true, 0) { Difficulty = 2 })).Status);
        Check.True(session.Snapshot.Get<LocalDungeonState>() is { Gate: 326, Definition.Id: 9591 });
        var saved = store.Account.Selected!.Gameplay;
        Check.True(!saved.Quests.Cleared.ContainsKey(3779) && saved.Quests.Active.ContainsKey(3170));
        Check.Equal((ushort)53, saved.Progression.Fatigue);
        foreach (byte level in new byte[] { 78, 84, 103, 106, 110 })
            Check.True(!(await Flags(actor with { Level = level })).Contains(3779u));
        Check.True(!(await Flags(actor, roster with { CharacterIds = [] })).Contains(3779u));
        Check.True(!(await Flags(actor, roster with { Epoch = 1 })).Contains(3779u));
        Check.True(!(await Flags(actor, channel: new(LocalChannelKind.SpecialLobby, true))).Contains(3779u));
        LocalCharacter WithStory(LocalQuestState state) => actor with { Gameplay = actor.Gameplay with { Quests = state } };
        var available = WithStory(story with { Cleared = story.Cleared.Add(3778, 1) });
        Check.True(LocalQuestsRules.AcceptanceIssue(available, quests.Get(3779)!, quests) is null);
        Check.True(!(await Flags(available)).Contains(3779u));
        Check.True(!(await Flags(WithStory(story with { Cleared = story.Cleared.Add(12950, 1) }))).Contains(3779u));
        var active = WithStory(story with { Active = story.Active.Add(3779, new(quests.Get(3779)!.Hash, [1], [])) });
        Check.True(!(await Flags(active)).Contains(3779u) && !routes.AllowsTransition(active, airport, island));
        var cleared = WithStory(story with { Cleared = story.Cleared.Add(3779, 1) });
        Check.True((await Flags(cleared, roster with { CharacterIds = [] })).Contains(3779u));
    }

    private static async Task DarkOrder()
    {
        using var provider = new PvfResourceProvider(Environment.GetEnvironmentVariable("DNF110_PVF_PATH")!,
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")!, budgetPolicy: ResourceBudgetPolicy.Client110);
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var roads = new LocalTownRoutes(provider);
        roads.Prepare();
        var store = new Client110BakalRaidTests.InMemoryBakalMailStore();
        var entry = new LocalEntryExecutor(store, new LocalEntryTests.SyntheticTemplates(), roads, quests);
        var dungeons = new LocalDungeonExecutor(store, roads, new LocalDungeonCatalog(provider, quests), entry, store, quests);
        await using var session = new GameSession(16, new Executor(dungeons));
        var context = new RouteContext(session, (_, _) => ValueTask.CompletedTask, (_, _) => ValueTask.CompletedTask)
            { Client110Bridge = true };
        var original = TownRouteCatalogTests.Character(100);
        var actor = original with { Town = 38, Area = 0, X = 2600, Y = 220, Gameplay = original.Gameplay with
            { Initialized = true, Progression = new(0, 13, 0, 36, 55, 156,
                LocalProgressionRules.DayKey(DateTimeOffset.UtcNow), 100, 80) { GrowType = 0x34 } } };
        var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 2, LocalEntryPhase.TownReady, [actor], actor);
        var roster = new Client110AccelerationRoster(account.Account, session.Id, account.Epoch, [actor.Id]);
        var town = new LocalChannelState(LocalChannelKind.Town, true);
        async Task<uint[]> Flags(LocalCharacter current, bool designated = true)
        {
            var selected = account with { Selected = current, Characters = [current] };
            await session.SubmitAsync(new Seed(selected, designated ? roster : roster with { CharacterIds = [] }, town));
            var flags = Client110QuestsCommerceModule.BuildClearedQuestIds(current, true, quests, selected, context);
            Check.Bytes(Client110QuestPackets.ClearedQuests(flags), Client110DungeonModule.BuildClearedQuestsN342(current, true, quests, context));
            Check.True(ReferenceEquals(current.Gameplay.Quests, session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Quests));
            return flags;
        }
        var chest = new LocalTownPoint(80, 0, 130, 220, 5);
        var gate = new LocalTownPoint(80, 3, 180, 160, 5);
        Check.True(roads.DungeonGate(80, 3) == 162);
        // A declared link alone is insufficient. The client must be able to
        // walk from the street through the bottom edge into the trigger.
        bool ReachesGate(string map)
        {
            string text = provider.ReadText("map/cataclysm/town/" + map, provider.BudgetPolicy.MaxScriptBytes);
            int[][] Rows(string tag, int width) => text.Split($"[{tag}]")[1].Split('[')[0]
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).Chunk(width).ToArray();
            var door = Rows("town movable area", 6).Single(row => row[4] == 80 && row[5] == 3);
            var walk = Rows("virtual movable area", 4);
            bool Covers(int[] rect, int x, int y) =>
                x >= rect[0] && x < rect[0] + rect[2] && y >= rect[1] && y < rect[1] + rect[3];
            int center = door[0] + door[2] / 2;
            return Enumerable.Range(280, door[1] - 280 + 1).All(y => walk.Any(rect => Covers(rect, center, y)));
        }
        Check.True(!ReachesGate("chesttown/chesttown_main.map"));
        Check.True(ReachesGate("destroyed_chesttown/destroyed_chesttown_main.map"));

        // The N map renders the road overlay and the dungeon icon separately.
        // Area 80/3 permission by itself satisfies neither display condition.
        var mapText = provider.ReadText("region/minimap/darkside.mm", provider.BudgetPolicy.MaxScriptBytes);
        var region = string.Join(' ', mapText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        string[] Blocks(string tag) => region.Split($"[{tag}]").Skip(1)
            .Select(part => part.Split($"[/{tag}]")[0].Trim()).ToArray();
        var icons = Blocks("world");
        var overlays = Blocks("addonImage");
        void CheckDarkOrderMap(uint[] ids, uint phase)
        {
            Check.True(ids.Contains(phase) && ids.Contains(12126u));
            Check.True(icons.Any(icon => icon.StartsWith("[index] 162 ", StringComparison.Ordinal)
                && icon.Contains($"[grid map] [quest] {phase} [level] 97 [/grid map]", StringComparison.Ordinal)),
                $"Missing Black Purgatory icon for Q{phase}");
            Check.True(overlays.Any(layer => layer.Contains($"[condition] `level` 97 [condition] `quest` {phase} "
                + "[image] `Interface2/worldmap/Step_1(Town)/ChestTown.img` 3", StringComparison.Ordinal)),
                $"Missing Chest Town road overlay for Q{phase}");
        }
        Check.True(!roads.AllowsTransition(TownRouteCatalogTests.Character(100, 12124, 12126), chest, gate));
        foreach (var current in new[] { actor with { Area = 1 }, actor, actor with { Town = 80, X = 1278, Y = 280 },
            actor with { Town = 80, Area = 3, Level = 101 } })
        {
            var ids = await Flags(current);
            Check.True(ids.Contains(12124u) && ids.Contains(12385u), $"Lv{current.Level} missing Chest Town 80/3 permission");
            Check.True(ids.Contains(12384u), $"Lv{current.Level} gate 162 needs the walkable Chest Town phase");
            Check.True(!ids.Intersect(new uint[] { 12394, 12395, 12411, 12422, 12881 }).Any());
            var view = TownRouteCatalogTests.Character(current.Level, ids.Select(id => checked((ushort)id)).ToArray());
            Check.True(roads.AllowsTransition(view, LocalTownRules.Point(actor), chest));
            Check.True(roads.AllowsTransition(view, chest, gate) && roads.AllowsTransition(view, gate, chest));
        }
        foreach (var ids in new[] { await Flags(actor, false), await Flags(actor with { Level = 99 }), await Flags(actor with { Level = 110 }) })
            Check.True(!ids.Intersect(new uint[] { 12384, 12385, 12394, 12395 }).Any());
        foreach (ushort id in new ushort[] { 12384, 12385, 12394, 12395 })
        {
            var active = actor.Gameplay.Quests.Active.Add(id, new(quests.Get(id)!.Hash, [1], []));
            var busy = actor with { Job = (byte)(id >= 12394 ? 4 : 0),
                Gameplay = actor.Gameplay with { Quests = actor.Gameplay.Quests with { Active = active } } };
            Check.True(!(await Flags(busy)).Intersect(new uint[] { 12384, 12385, 12394, 12395 }).Any());
        }
        var story = actor.Gameplay.Quests;
        var early = story with { Active = story.Active.Add(3170, new(quests.Get(3170)!.Hash, [1], []))
            .Add(8885, new(quests.Get(8885)!.Hash, [1], [])), Cleared = story.Cleared.Add(21094, 1) };
        var returning = actor with { Town = 80, X = 1278, Y = 280, Gameplay = actor.Gameplay with { Quests = early } };
        var replay = await Flags(returning);
        CheckDarkOrderMap(replay, 12384);
        Check.True(replay.Contains(12385u) && !replay.Contains(3170u) && !replay.Contains(8885u));
        var next = actor with { Gameplay = actor.Gameplay with { Quests = story with { Cleared = story.Cleared.Add(12383, 1) } } };
        Check.True(!(await Flags(next)).Intersect(new uint[] { 12384, 12385, 12394, 12395 }).Any());
        var available = actor with { Gameplay = actor.Gameplay with { Quests = actor.Gameplay.Quests with
            { Cleared = actor.Gameplay.Quests.Cleared.Add(12384, 1) } } };
        Check.True(!(await Flags(available)).Contains(12385u));
        foreach (byte job in new byte[] { 4, 14 })
        {
            var alternate = await Flags(actor with { Job = job });
            CheckDarkOrderMap(alternate, 12394);
            Check.True(alternate.Contains(12395u) && !alternate.Contains(12384u) && !alternate.Contains(12385u));
        }

        roads.RelaxedClient110QuestGates = true;
        var assets = new LocalAssetsSnapshot(session.Id, account.Epoch, actor.Id, actor.Revision, []);
        store.Seed(account, assets);
        await session.SubmitAsync(new Seed(account, assets, roster, town, LocalDungeonState.Empty));
        foreach (var destination in new[] { chest, gate })
        {
            var from = store.Account.Selected!;
            var move = new LocalTownChangeCommand(destination.Town, (byte)destination.Area, destination.X, destination.Y,
                destination.Direction, from.Town, (byte)from.Area);
            Check.Equal("TownAreaChanged", (await session.SubmitAsync(move)).Status);
        }
        Check.Equal("SelectorOpened", (await session.SubmitAsync(new LocalDungeonSelectCommand(100003421) { Client110Native = true })).Status);
        Check.Equal((ushort)55, store.Account.Selected!.Gameplay.Progression.Fatigue);
        Check.Equal("EntryStarted", (await session.SubmitAsync(new LocalDungeonEnterCommand(100003421, true, 0) { Difficulty = 2 })).Status);
        Check.True(session.Snapshot.Get<LocalDungeonState>() is { Gate: 162, Definition.Id: 100003421 });
        Check.True(store.Account.Selected!.Gameplay.Quests.Cleared.IsEmpty);
        Check.Equal((ushort)53, store.Account.Selected!.Gameplay.Progression.Fatigue);
    }

    private static async Task FinalStages()
    {
        using var provider = new PvfResourceProvider(Environment.GetEnvironmentVariable("DNF110_PVF_PATH")!,
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")!, budgetPolicy: ResourceBudgetPolicy.Client110);
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var roads = new LocalTownRoutes(provider);
        roads.Prepare();
        var catalog = new LocalDungeonCatalog(provider, quests);
        var gaps = new List<string>();
        async Task Visit(byte level, uint id, int gate, params (ushort Town, byte Area)[] path)
        {
            var store = new Client110BakalRaidTests.InMemoryBakalMailStore();
            var entry = new LocalEntryExecutor(store, new LocalEntryTests.SyntheticTemplates(), roads, quests);
            var executor = new LocalDungeonExecutor(store, roads, catalog, entry, store, quests);
            await using var session = new GameSession(16, new Executor(executor));
            var context = new RouteContext(session, (_, _) => ValueTask.CompletedTask, (_, _) => ValueTask.CompletedTask)
                { Client110Bridge = true };
            var template = TownRouteCatalogTests.Character(level);
            var actor = template with { Town = path[0].Town, Area = path[0].Area, Gameplay = template.Gameplay with
                { Initialized = true, Progression = new(0, 13, 0, 36, 55, 156,
                    LocalProgressionRules.DayKey(DateTimeOffset.UtcNow), 100, 80) { GrowType = 0x34 } } };
            var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 2, LocalEntryPhase.TownReady, [actor], actor);
            var roster = new Client110AccelerationRoster(account.Account, session.Id, account.Epoch, [actor.Id]);
            var assets = new LocalAssetsSnapshot(session.Id, account.Epoch, actor.Id, actor.Revision, []);
            store.Seed(account, assets);
            await session.SubmitAsync(new Seed(account, assets, roster, new LocalChannelState(LocalChannelKind.Town, true), LocalDungeonState.Empty));
            var flags = Client110QuestsCommerceModule.BuildClearedQuestIds(actor, true, quests, account, context);
            var view = TownRouteCatalogTests.Character(level, flags.Select(x => checked((ushort)x)).ToArray());
            Check.True(!flags.Intersect(new uint[] { 12422, 12950 }).Any());
            Check.True(flags.Contains(13748u) == (level is >= 105 and <= 108));
            if (level == 102)
                Check.True(flags.Contains(12384u) && !flags.Contains(12394u) && flags.Contains(12881u) && flags.Contains(12911u));
            if (level >= 103)
                Check.True(flags.Contains(13595u) && !flags.Contains(13576u));
            foreach (var destination in path.Skip(1))
            {
                var current = store.Account.Selected!;
                bool portal = current.Town == 139 && destination.Town is 156 or 166;
                var to = portal ? new LocalTownPoint(destination.Town, destination.Area, 200, 320, 5)
                    : new LocalTownPoint(destination.Town, destination.Area, 230, 240, 5);
                string step = $"Lv{level} {current.Town}/{current.Area}->{to.Town}/{to.Area}";
                // The Saint Land route uses an explicit event-only condition checked by the C36 owner.
                roads.RelaxedClient110QuestGates = false;
                if (portal)
                    Check.True(roads.AllowsSeriaWarp(view, LocalTownRules.Point(current), to, 5),
                        $"Missing Wahrheit warp button: {step}");
                if (to.Town != 97 && !roads.AllowsTransition(view, LocalTownRules.Point(current), to))
                    gaps.Add(step);
                roads.RelaxedClient110QuestGates = true;
                var move = new LocalTownChangeCommand(to.Town, destination.Area, to.X, to.Y, to.Direction,
                    current.Town, (byte)current.Area) { TransitionKind = portal ? (byte)5 : (byte)0, Client110WarpGateButton = true };
                var status = (await session.SubmitAsync(move)).Status;
                Check.True(status == "TownAreaChanged", $"{step} owner: {status}");
            }
            Check.Equal("SelectorOpened", (await session.SubmitAsync(new LocalDungeonSelectCommand(id) { Client110Native = true })).Status);
            Check.True(session.Snapshot.Get<LocalDungeonState>()!.Permissions.Contains(id), $"Lv{level} missing {id}");
            Check.Equal((ushort)55, store.Account.Selected!.Gameplay.Progression.Fatigue);
            var admission = await session.SubmitAsync(new LocalDungeonEnterCommand(id, true, 0) { Difficulty = 2 });
            Check.True(admission.Status == "EntryStarted", $"Lv{level} {id}: {admission.Status}");
            Check.Equal("Loaded", (await session.SubmitAsync(new LocalDungeonLoadedCommand())).Status);
            var run = session.Snapshot.Get<LocalDungeonState>()!;
            Check.True(run.Gate == gate && run.Definition?.Id == id && run.Scene?.MapId > 0);
            Check.True(store.Account.Selected!.Gameplay.Quests.Cleared.IsEmpty);
            Check.Equal((ushort)53, store.Account.Selected!.Gameplay.Progression.Fatigue);
        }
        await Visit(101, 100003422, 197, (80,3), (97,0));
        await Visit(102, 100003423, 324, (97,0), (80,0), (143,1), (143,0));
        await Visit(102, 100003423, 324, (80,0), (143,1), (143,2));
        await Visit(103, 100003424, 329, (6,0), (6,3), (137,0), (137,1));
        await Visit(104, 100003425, 326, (137,1), (137,0), (6,3), (6,0), (6,4), (9,0), (14,0), (14,4), (22,1), (22,2));
        await Visit(105, 100003426, 338, (22,2), (22,1), (14,4), (14,0), (9,0), (6,4), (6,0), (139,0), (156,0), (156,1));
        await Visit(106, 100003426, 338, (6,0), (139,0), (156,0), (156,1));
        await Visit(107, 100003427, 338, (6,0), (139,0), (156,0), (156,1));
        await Visit(108, 100003428, 338, (6,0), (139,0), (156,0), (156,1));
        await Visit(109, 100003429, 345, (156,1), (156,0), (139,0), (166,0), (166,1));
        await Visit(109, 100003429, 345, (6,0), (139,0), (166,0), (166,1));
        Check.True(gaps.Count == 0, "Missing projected roads: " + string.Join(", ", gaps));
    }

    private static async Task LaterPassages()
    {
        using var provider = new PvfResourceProvider(Environment.GetEnvironmentVariable("DNF110_PVF_PATH")!,
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")!, budgetPolicy: ResourceBudgetPolicy.Client110);
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var roads = new LocalTownRoutes(provider);
        roads.Prepare();
        await using var session = new GameSession(16, new Executor());
        var context = new RouteContext(session, (_, _) => ValueTask.CompletedTask, (_, _) => ValueTask.CompletedTask)
            { Client110Bridge = true };
        async Task<uint[]> Flags(LocalCharacter current, bool designated = true)
        {
            var actor = current with { Gameplay = current.Gameplay with { Initialized = true } };
            var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 3, LocalEntryPhase.TownReady, [actor], actor);
            var roster = new Client110AccelerationRoster(account.Account, session.Id, account.Epoch, designated ? [actor.Id] : []);
            await session.SubmitAsync(new Seed(account, roster, new LocalChannelState(LocalChannelKind.Town, true)));
            var ids = Client110QuestsCommerceModule.BuildClearedQuestIds(actor, true, quests, account, context);
            Check.True(!ids.Contains(12950u));
            if (current.Level != 102 && current is not { Level: 103, Town: 143 }) Check.True(!ids.Contains(12881u));
            Check.True(ReferenceEquals(actor.Gameplay.Quests, session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Quests));
            return ids;
        }
        async Task Walk(LocalCharacter actor, params (ushort Town, ushort Area)[] path)
        {
            var ids = await Flags(actor);
            var view = TownRouteCatalogTests.Character(actor.Level, ids.Select(x => checked((ushort)x)).ToArray());
            LocalTownPoint Point((ushort Town, ushort Area) p) => new(p.Town, p.Area, 230, 300, 5);
            for (int i = 1; i < path.Length; i++)
                Check.True(roads.AllowsTransition(view, Point(path[i - 1]), Point(path[i])),
                    $"Lv{actor.Level} road {path[i - 1]} to {path[i]}");
        }
        foreach (byte level in new byte[] { 85, 86, 87 })
            await Walk(TownRouteCatalogTests.Character(level), (30,2), (30,1), (31,3), (31,1), (31,2), (54,3), (54,1), (54,2));
        foreach (byte level in new byte[] { 88, 89, 90, 91 })
            await Walk(TownRouteCatalogTests.Character(level), (54,2), (54,1), (35,2));
        await Walk(TownRouteCatalogTests.Character(92) with { Town = 35, Area = 2 }, (35,2), (35,0), (31,1));
        await Walk(TownRouteCatalogTests.Character(104), (14,4), (22,1), (22,2));
        var sanctuary = TownRouteCatalogTests.Character(102);
        var priest = sanctuary with { Job = 4, Gameplay = sanctuary.Gameplay with
            { Progression = sanctuary.Gameplay.Progression with { GrowType = 0x34 } } };
        var alternate = await Flags(priest);
        Check.True(alternate.Contains(12394u) && !alternate.Contains(12384u) && alternate.Contains(12911u));
        var exit = sanctuary with { Level = 103, Town = 143, Area = 0 };
        var exitFlags = await Flags(exit);
        Check.True(exitFlags.Contains(12881u) && exitFlags.Contains(12911u));
        foreach (var wing in new ushort[] { 0, 2 })
        {
            var leaving = TownRouteCatalogTests.Character(103, exitFlags.Select(x => checked((ushort)x)).ToArray());
            Check.True(roads.AllowsTransition(leaving, new(143, wing, 230, 300, 5), new(143, 1, 230, 300, 5)));
            Check.True(roads.AllowsTransition(leaving, new(143, 1, 230, 300, 5), new(80, 0, 230, 300, 5)));
        }
        foreach (var (level, id, prior) in new (byte, ushort, ushort)[] { (102,12384,12383), (102,12881,12880),
            (102,12911,12909), (103,13595,13594), (105,13748,13764) })
        {
            var plain = TownRouteCatalogTests.Character(level);
            var active = plain.Gameplay.Quests.Active.Add(id, new(quests.Get(id)!.Hash, [1], []));
            var busy = plain with { Gameplay = plain.Gameplay with { Quests = plain.Gameplay.Quests with { Active = active } } };
            Check.True(!(await Flags(plain, false)).Contains((uint)id));
            Check.True(!(await Flags(busy)).Contains((uint)id));
            Check.True(!(await Flags(TownRouteCatalogTests.Character(level, prior))).Contains((uint)id));
        }
        await Walk(TownRouteCatalogTests.Character(105) with { Town = 22, Area = 2 }, (22,2), (22,1), (14,4));
        await Walk(TownRouteCatalogTests.Character(105) with { Town = 38, Area = 1, RoomReturnPoint = new(22,1,230,300,5) },
            (22,1), (14,4));
        foreach (byte level in new byte[] { 84, 92, 93, 105, 110 })
            Check.True(!(await Flags(TownRouteCatalogTests.Character(level))).Intersect(new uint[] { 3779, 4832, 5935 }).Any());
        foreach (var (id, prerequisite) in new (ushort, ushort)[] { (4832, 4831), (5935, 5933) })
        {
            var current = TownRouteCatalogTests.Character(85);
            var story = current.Gameplay.Quests;
            var active = story with { Active = story.Active.Add(id, new(quests.Get(id)!.Hash, [1], [])) };
            Check.True(!(await Flags(current with { Gameplay = current.Gameplay with { Quests = active } })).Contains((uint)id));
            Check.True(!(await Flags(TownRouteCatalogTests.Character(85, prerequisite))).Contains((uint)id));
            Check.True(!(await Flags(current, false)).Contains((uint)id));
            Check.True((await Flags(TownRouteCatalogTests.Character(85, id), false)).Contains((uint)id));
        }
        foreach (ushort phase in new ushort[] { 3975, 3989 })
            Check.True(!(await Flags(TownRouteCatalogTests.Character(85, phase))).Contains(4832u));
        Check.True((await Flags(TownRouteCatalogTests.Character(85, 3975, 4832))).Contains(5935u));
    }

    private static async Task Projection(byte level, bool designated, bool boosted)
    {
        using var provider = new PvfResourceProvider(Environment.GetEnvironmentVariable("DNF110_PVF_PATH")!,
            Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH")!, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalQuestCatalog(provider);
        catalog.Prepare();
        await using var session = new GameSession(16, new Executor());
        var template = level == 30 ? TownRouteCatalogTests.Character(level, 3156, 3160) : TownRouteCatalogTests.Character(level);
        var actor = template with { Town = 39, Area = 0, Revision = 12, Gameplay = template.Gameplay with { Initialized = true } };
        var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 2, LocalEntryPhase.TownReady, [actor], actor);
        var assets = new LocalAssetsSnapshot(session.Id, account.Epoch, actor.Id, actor.Revision, []);
        if (boosted)
        {
            var instance = Guid.NewGuid();
            var receipt = new LocalRewardReceipt($"level100-capsule:{instance:N}:10",
                JsonSerializer.Serialize(new { Request = new LocalLevel100CapsuleCommand(65, 0, 0, 193, 1, 0, 7),
                    Source = instance, Template = 490016725u, Hash = new string('E', 64), Target = level }),
                JsonSerializer.Serialize(new { Version = 1, Level = level, Experience = 123456789UL, Sp = 19, Tp = 11, Grow = 1 }), 10);
            assets = assets with { Receipts = assets.Receipts.Add(receipt.Key, receipt) };
        }
        var roster = new Client110AccelerationRoster(account.Account, session.Id, account.Epoch, designated ? [actor.Id] : []);
        var channel = new LocalChannelState(LocalChannelKind.Town, true);
        await session.SubmitAsync(new Seed(account, assets, roster, channel), default);
        var sent = new List<WirePacket>();
        var context = new RouteContext(session, (raw, _) =>
        {
            sent.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        var real = actor.Gameplay.Quests;
        var original = Client110QuestsCommerceModule.BuildClearedQuestIds(actor, true, catalog, account);
        async Task<HashSet<uint>> Refresh(LocalCharacter selected)
        {
            sent.Clear();
            await Client110QuestsCommerceModule.ProjectQuestsInternalAsync(context, 7, selected, catalog, assets, default, true);
            Check.True(sent[^3].Opcode == 561 && sent[^2].Opcode == 21 && sent[^1].Opcode == 342);
            var data = sent[^1].Body;
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(data);
            Check.Equal(data.Length, 4 + (int)count * 4);
            var flags = Enumerable.Range(0, (int)count).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i*4+4))).ToArray();
            Check.True(flags.SequenceEqual(flags.Distinct().Order()));
            return flags.ToHashSet();
        }
        var visible = await Refresh(actor);
        Check.True(ReferenceEquals(real, session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Quests));
        Check.True(ReferenceEquals(assets, session.Snapshot.Get<LocalAssetsSnapshot>()));
        Check.True(visible.IsSupersetOf(original));
        if ((!designated && !boosted) || level < 14)
        {
            Check.True(visible.SetEquals(original));
            return;
        }
        foreach (uint id in new uint[] { 3195, 3223, 3226, 3155, 3156, 3160 })
            Check.True(visible.Contains(id), $"Lv{level} missing map or road Q{id}");
        foreach (uint id in new uint[] { 3248, 3250, 3332, 3513, 3514, 3516, 3554, 3618, 3697, 3757, 3883, 4870, 6038, 13576, 12126 })
            Check.True(visible.Contains(id) == (level >= 100), $"Lv{level} map or road Q{id}");
        Check.True(!visible.Overlaps(Client110QuestPackets.ProtectedSpecialChannelQuestIds
            .Concat(Client110QuestPackets.Client110MainlineEndpointQuestIds).Concat(new uint[] { 3154, 3194, 12154, 12950 })));
        Check.True(visible.SetEquals(await Refresh(actor)));
        if (level != 30) return;

        var active = actor with { Gameplay = actor.Gameplay with
            { Quests = real with { Active = real.Active.Add(3195, new(catalog.Get(3195)!.Hash, [1], [])) } } };
        await session.SubmitAsync(new Seed(account with { Selected = active, Characters = [active] }), default);
        Check.True(!(await Refresh(active)).Contains(3195u));
        Check.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(sent[0].Body));
        Check.True(sent.Count(p => p.Opcode == 561) == 2);
        await session.SubmitAsync(new Seed(account, roster with { CharacterIds = [] }), default);
        Check.True((await Refresh(actor)).SetEquals(original));
    }
}

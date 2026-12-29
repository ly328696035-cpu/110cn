using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class Client110Quest7903Tests
{
    public static IEnumerable<(string, Func<Task>)> Cases()
    {
        yield return ("110CN Q7904 committed boss clear permits the ending NPC layer and quest hand-in", () => PromisedLand(false));
        yield return ("110CN Q7904 early boss confirmation retains one settlement across the NPC layer", () => PromisedLand(true));
        yield return ("110CN Q7904 ending move during pending confirmation retains the original kill", () => PromisedLand(true, moveBeforeKill: true));
        if (Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is { Length: > 0 } pvfPath
            && Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is { Length: > 0 } profilePath)
            yield return ("110CN Q7904 King difficulty real 110 resources through hand-in and exit",
                () => PromisedLandResources(pvfPath, profilePath));
        yield return ("Quest 7903 library maze binds secret-room AIC boss 6111 on layered map 655567", ParseSecretRoomAicBoss);
        yield return ("Quest 7903 dummy 70216 still blocks boss room 655566 while secret-room AIC clear finishes the map objective", SecretRoomAicClearCompletesQuest);
        yield return ("Friendly-only cinematic AIC layers stay non-combat and existing monster-boss layers keep their actors", OtherLayerShapesUnchanged);
    }

    private const string Quest7903 = """
[grade]
`[mission]`
[job]
`[all]`
[level]
84 10000
[type]
`[clear map]`
[sub type]
-1
[int data]
655567
[/int data]
[dungeon info]
195 -1
[/dungeon info]
""";

    private const string LibraryDungeon = """
[basis level]
84
[minimum required level]
84
[maze info]
[quest connection]
0 7903 -1
[size]
3 2
[greed]
`FFFFFF`
[map specification]
`map` 0 0 655563
`map` 0 1 655564
`map` 1 0 655565
`map` 1 1 655562
`boss` 2 0 655566
`layered` 2 0 655567
[/map specification]
[start map]
1 1
[/start map]
[boss map]
2 0
[/boss map]
""";

    private const string StartRoom = """
[ai character]
6111 400 240 0 `[monster]` `[boss]` 0 0
[/ai character]
""";

    private const string BossRoom = """
[monster]
69716 1 0 320 240 0 1 1 `[fixed]` `[normal]`
69716 1 0 480 260 0 1 1 `[fixed]` `[normal]`
69715 1 0 560 220 0 1 1 `[fixed]` `[normal]`
69715 1 0 640 280 0 1 1 `[fixed]` `[normal]`
69715 1 0 720 240 0 1 1 `[fixed]` `[normal]`
70216 1 0 2081 240 0 1 1 `[fixed]` `[dummy]` `[boss]`
[/monster]
""";

    private const string SecretRoom = """
[ai character]
6111 420 250 0 `[monster]` `[boss]` 0 0
[/ai character]
""";

    private static LocalDungeonDefinition ParseLibrary(string secret = SecretRoom, string boss = BossRoom) =>
        LocalDungeonCatalog.ParseDefinition(195, LibraryDungeon,
            id => id == 655562 ? StartRoom : id == 655566 ? boss : id == 655567 ? secret : "",
            code => code is 69715 or 69716 or 70216, mazeIndex: 0, mainline: true,
            knownAic: code => code == 6111, isClient110: true)!;

    private static Task ParseSecretRoomAicBoss()
    {
        var definition = ParseLibrary();
        Check.Equal(195u, definition.Id);
        Check.True(definition.QuestConnections.SetEquals([7903]));
        Check.True(definition.Client110RelaxedStory);
        Check.Equal((byte)1, definition.Start.X);
        Check.Equal((byte)1, definition.Start.Y);
        Check.Equal(655562u, definition.Start.MapId);
        Check.Equal(1, definition.Start.Monsters.Length);
        Check.True(definition.Start.Monsters[0] is { Code: 6111, Type: 3, BlocksRoom: true, Dummy: false, AiScriptIndex: 0 });

        var boss = definition.Rooms.Single(room => room.X == 2 && room.Y == 0);
        Check.Equal(655566u, boss.MapId);
        Check.Equal(6, boss.Monsters.Length);
        Check.True(boss.Monsters.Take(5).All(monster => monster.Code is 69715 or 69716 && monster is { Type: 0, Dummy: false, BlocksRoom: true }));
        Check.True(boss.Monsters[5] is { Code: 70216, Type: 3, Dummy: true, BlocksRoom: true });
        Check.Equal(655567u, boss.CinematicLayer?.MapId ?? 0u);
        Check.True(!boss.MapAliases.Contains(655567u));
        Check.Equal(1, boss.CinematicLayer!.Monsters.Length);
        Check.True(boss.CinematicLayer.Monsters[0] is { Code: 6111, Type: 3, BlocksRoom: true, Dummy: false, AiScriptIndex: 0 });
        Check.True(boss.CinematicLayer.Companions.IsEmpty);
        Check.True(LocalWisdomStory.Layer(definition, boss), "Secret room 655567 must be a combat layer after AIC 6111 is bound");
        return Task.CompletedTask;
    }

    private static async Task SecretRoomAicClearCompletesQuest()
    {
        var quest = LocalQuestCatalog.Parse(7903, Quest7903, retainUnsupportedEligibility: false, isClient110: true);
        Check.Equal(LocalQuestKind.ClearMap, quest.Kind);
        Check.True(quest.Data.SequenceEqual([655567]));
        var definition = ParseLibrary();
        var quests = new QuestCatalog(quest);
        await using var fixture = await LocalGmGameTests.New("quest-7903-secret-room");
        var selected = fixture.Account.Selected! with
        {
            Level = 84,
            Gameplay = fixture.Account.Selected.Gameplay with
            {
                Initialized = true,
                Quests = LocalQuestState.Empty with
                {
                    Active = ImmutableDictionary<ushort, LocalActiveQuest>.Empty.Add(7903, LocalQuestsRules.InitialActive(quest))
                }
            }
        };
        using (var write = await fixture.Store.PrepareGameplayChangeAsync(fixture.Account, fixture.Assets, selected, fixture.Assets, default))
        { write.Commit(); fixture.Account = write.ProposedAccount; fixture.Assets = write.ProposedAssets; }

        var boss = definition.Rooms.Single(room => room.MapId == 655566);
        var run = new LocalDungeonState(fixture.Account.OwnerGuid, fixture.Account.Epoch, fixture.Account.Selected!.Id,
            LocalDungeonPhase.Loading, 186, [definition.Id], definition)
        {
            RunId = Guid.NewGuid(),
            Room = boss,
            ActorFirst = 402,
            RewardLevel = 84,
            Visited = ImmutableHashSet.Create((boss.X, boss.Y)),
            MonsterExperienceTotals = [0, 0, 0, 0]
        };
        fixture.Apply(new CommandEffect("Seed", new SeedRunOutcome(fixture.Account, fixture.Assets, run)));
        var nav = new LocalDungeonExecutor(fixture.Store, new TownRoutes(), new DungeonCatalog(definition), new FoundationExecutor(), fixture.Store, quests, clientDelegatedCombat: true);
        var combat = new LocalDungeonCombatExecutor(fixture.Store, quests, new ProgressionCatalog(), new ExpCatalog(), new FoundationExecutor(), enabled: true);

        var loaded = (LocalDungeonOutcome)fixture.Apply(await nav.ExecuteAsync(new LocalDungeonLoadedCommand(), fixture.Context, default)).Outcome!;
        Check.Equal(LocalDungeonStatus.Loaded, loaded.Result);
        Check.True(!loaded.Run.ClearedRooms.Contains((boss.X, boss.Y)));
        Check.Equal(1u, fixture.Account.Selected!.Gameplay.Quests.Active[7903].Remaining[0]);

        ushort first = LocalDungeonNavigation.ActorBase(fixture.Run!);
        for (int i = 0; i < 5; i++)
        {
            var kill = (LocalDungeonCombatOutcome)fixture.Apply(await combat.ExecuteAsync(
                PlayerKill(checked((ushort)(first + i)), fixture.Account.Selected!.Id), fixture.Context, default)).Outcome!;
            Check.True(kill.Result == LocalDungeonCombatStatus.Accepted, kill.Reason ?? "normal kill rejected");
        }
        Check.True(!fixture.Run!.DeadActors.Contains(checked((ushort)(first + 5))), "Dummy 70216 must remain alive after the five normals die");
        Check.True(!LocalDungeonCombatRules.RoomCleared(fixture.Run, boss), "Dummy 70216 still blocks boss room 655566");
        Check.True(!fixture.Run.ClearedRooms.Contains((boss.X, boss.Y)));
        Check.Equal(1u, fixture.Account.Selected!.Gameplay.Quests.Active[7903].Remaining[0]);

        var toLayer = (LocalDungeonOutcome)fixture.Apply(await nav.ExecuteAsync(
            new LocalDungeonMoveCommand(boss.X, boss.Y) { Layer = true, Sequence = 21 }, fixture.Context, default)).Outcome!;
        Check.Equal(LocalDungeonStatus.RoomStarted, toLayer.Result);
        Check.True(toLayer.Run.InCinematicLayer);
        Check.Equal(655567u, toLayer.Run.Scene!.MapId);
        Check.Equal(1, toLayer.Run.Scene.Monsters.Length);

        var layerLoaded = (LocalDungeonOutcome)fixture.Apply(await nav.ExecuteAsync(new LocalDungeonLoadedCommand(), fixture.Context, default)).Outcome!;
        Check.Equal(LocalDungeonStatus.Loaded, layerLoaded.Result);
        Check.True(LocalWisdomStory.Loaded(layerLoaded.Run));
        Check.Equal(1u, fixture.Account.Selected!.Gameplay.Quests.Active[7903].Remaining[0]);

        ushort aic = LocalDungeonNavigation.SceneActorBase(layerLoaded.Run);
        var bossKill = (LocalDungeonCombatOutcome)fixture.Apply(await combat.ExecuteAsync(
            PlayerKill(aic, fixture.Account.Selected!.Id), fixture.Context, default)).Outcome!;
        Check.True(bossKill.Result == LocalDungeonCombatStatus.Accepted, bossKill.Reason ?? "secret-room AIC kill rejected");
        Check.True(bossKill.Run.ClearedRooms.Contains((boss.X, boss.Y)), "Clearing AIC 6111 must record the secret-room cell");
        Check.True(bossKill.Run.DungeonCleared, "Secret-room AIC boss clear must complete dungeon 195");
        Check.Equal(0u, fixture.Account.Selected!.Gameplay.Quests.Active[7903].Remaining[0]);
        Check.True(!bossKill.Run.DeadActors.Contains(checked((ushort)(first + 5))), "Quest 7903 does not require dummy 70216 death");
    }

    private sealed record SeedStory(SeedRunOutcome Seed) : SessionCommand;
    private sealed class StoryExecutor : ICommandExecutor
    {
        public ICommandExecutor Inner { get; set; } = new FoundationExecutor();
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => command is SeedStory seed ? ValueTask.FromResult(new CommandEffect("Seed", seed.Seed)) : Inner.ExecuteAsync(command, context, token);
    }

    private static async Task PromisedLandResources(string path, string profile)
    {
        using var pvf = new PvfResourceProvider(path, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        int limit = pvf.BudgetPolicy.MaxListBytes;
        var dungeons = pvf.ReadIndex("dungeon", limit).Entries;
        var maps = pvf.ReadIndex("map", limit).Entries;
        var monsters = pvf.ReadIndex("monster", limit).Entries;
        var actors = pvf.ReadIndex("aicharacter", limit).Entries;
        var quests = new LocalQuestCatalog(pvf);
        quests.Prepare([7902, 7903, 7904, 7905]);
        var definition = LocalDungeonCatalog.ParseDefinition(9611, pvf.ReadText(dungeons[9611], limit),
            id => pvf.ReadDungeonMapText(maps[id], limit), id => monsters.ContainsKey(id),
            mazeIndex: 1, mainline: true, knownAic: id => actors.ContainsKey(id), isClient110: true)!
            .SelectEnterDifficulty(7904, 3)!;
        await PromisedLandFlow(definition, quests.Get(7904)!, false);
    }

    private static Task PromisedLand(bool early, bool moveBeforeKill = false)
    {
        // Synthetic extract of the second maze of 9611. Only the ending layer contains Ian.
        const string dungeon = """
[basis level]
84
[minimum required level]
84
[maze info]
[size]
1 1
[maze info]
[quest connection]
0 7904 -1
[size]
3 2
[greed]
`AAJJEE
BBGGAA`
[map specification]
`map` 0 1 655568 `map` 1 1 655569 `map` 1 0 655570 `boss` 2 0 655571 `layered` 2 0 655572
[/map specification]
[start map]
0 1
[/start map]
[boss map]
2 0
[/boss map]
""";
        var definition = LocalDungeonCatalog.ParseDefinition(9611, dungeon,
            id => id == 655571 ? "[monster]\n107012136 1 0 1332 362 0 1 1 `[fixed]` `[dummy]` `[boss]`\n[/monster]\n"
                : id == 655572 ? "[NPC]\n441 `[left]` 727 239 0\n[/NPC]\n" : "",
            code => code == 107012136, mazeIndex: 1, mainline: true, isClient110: true)!;
        var quest = LocalQuestCatalog.Parse(7904, Quest7903.Replace("655567", "655572").Replace("195 -1", "9611 -1")
            + "\n[npc index]\n100000118\n[complete npc index]\n100000118\n[pre required quest]\n7903\n[/pre required quest]\n",
            retainUnsupportedEligibility: false, isClient110: true);
        return PromisedLandFlow(definition, quest, early, moveBeforeKill);
    }

    private static async Task PromisedLandFlow(LocalDungeonDefinition definition, LocalQuestDefinition quest, bool early, bool moveBeforeKill = false)
    {
        var quests = new QuestCatalog(quest);
        var root = new StoryExecutor();
        await using var session = new GameSession(32, root);
        await using var fixture = await LocalGmGameTests.New(early ? "quest-7904-early" : "quest-7904-ending", owner: session.Id);
        var selected = fixture.Account.Selected! with
        {
            Level = 85, Gameplay = fixture.Account.Selected.Gameplay with
            {
                Initialized = true, Quests = LocalQuestState.Empty with
                {
                    Cleared = LocalQuestState.Empty.Cleared.Add(7903, 1).Add(7902, 1),
                    Active = LocalQuestState.Empty.Active.Add(7904, LocalQuestsRules.InitialActive(quest))
                }
            }
        };
        using (var write = await fixture.Store.PrepareGameplayChangeAsync(fixture.Account, fixture.Assets, selected, fixture.Assets, default))
        { write.Commit(); fixture.Account = write.ProposedAccount; fixture.Assets = write.ProposedAssets; }
        var boss = definition.Rooms.Single(room => room.MapId == 655571);
        var run = new LocalDungeonState(session.Id, fixture.Account.Epoch, selected.Id, LocalDungeonPhase.Loading, 39, [9611], definition)
        {
            RunId = Guid.NewGuid(), Room = boss, ActorFirst = 402, RewardLevel = 85,
            Visited = ImmutableHashSet.Create((boss.X, boss.Y)), MonsterExperienceTotals = [0, 0, 0, 0]
        };
        var nav = new LocalDungeonExecutor(fixture.Store, new TownRoutes(), new DungeonCatalog(definition), new FoundationExecutor(), fixture.Store, quests, clientDelegatedCombat: true);
        var combat = new LocalDungeonCombatExecutor(fixture.Store, quests, new ProgressionCatalog(), new ExpCatalog(), new LocalRevivalExecutor(fixture.Store, nav), enabled: true);
        var settlement = new LocalDungeonSettlementExecutor(fixture.Store, fixture.Store, combat);
        root.Inner = new LocalQuestsExecutor(fixture.Store, quests, new ProgressionCatalog(), _ => null, settlement, delegatedCombat: true);
        await session.SubmitAsync(new SeedStory(new(fixture.Account, fixture.Assets, run)), default);
        var sent = new List<WirePacket>();
        var context = new RouteContext(session, (raw, _) =>
        {
            sent.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        var routes = new RouteRegistry(Client110QuestsCommerceModule.Routes(Client110DungeonModule.Routes([], quests), quests));
        ushort sequence = 1;
        async Task<string> Send(ushort opcode, byte[] body)
        {
            Check.True(routes.TryGet(new RouteKey(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode), out var handler));
            var raw = PacketCodec.EncodeGame(PacketDirection.ClientToServer, 1, opcode, sequence++, body);
            return (await handler.HandleAsync(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ClientToServer), context, default)).Outcome;
        }
        Check.Equal("LocalDungeonLoaded", await Send(37, new byte[8]));
        ushort actor = LocalDungeonNavigation.ActorBase(session.Snapshot.Get<LocalDungeonState>()!);
        var confirm = new byte[39];
        BinaryPrimitives.WriteUInt16LittleEndian(confirm, selected.Id);
        BinaryPrimitives.WriteUInt16LittleEndian(confirm.AsSpan(2), actor);
        if (early) Check.Equal("LocalDungeonSettlementPendingConfirmation", await Send(117, confirm));
        var move = new byte[118]; move[0] = 1; move[10] = 1;
        Check.Equal("LocalDungeonRejected", await Send(45, move));
        move[0] = 2;
        ushort moveSequence = sequence;
        if (moveBeforeKill)
        {
            move[100] = 77;
            Check.Equal("LocalDungeonLayerDeferred", await Send(45, move));
            move[100] = 88;
            Check.Equal("LocalDungeonLayerDeferred", await Send(45, move));
            var waiting = session.Snapshot.Get<LocalDungeonState>()!;
            Check.True(!waiting.InCinematicLayer && !waiting.DungeonCleared && waiting.DeadActors.IsEmpty);
            Check.Equal(moveSequence, waiting.PendingWisdomLayer!.Sequence);
            Check.True(session.Snapshot.Get<LocalDungeonSettlementState>()?.Current(session.Snapshot.Get<LocalAccountSnapshot>()!, waiting) != true);
        }
        Check.True(!session.Snapshot.Get<LocalAssetsSnapshot>()!.Receipts.ContainsKey(LocalDungeonSettlementRules.EntryKey(run)));
        byte[] report = PlayerKill(actor, selected.Id).CompleteBody.ToArray();
        Check.Equal("LocalDungeonCombatAccepted", await Send(39, early ? report[..^4] : report));
        var cleared = session.Snapshot.Get<LocalDungeonState>()!;
        Check.True(cleared.DungeonCleared && cleared.DeadActors.Contains(actor));
        var active = sent.Last(p => p.Class == 0 && p.Opcode == 561).Body;
        Check.Equal(7904, (int)BinaryPrimitives.ReadUInt16LittleEndian(active.AsSpan(4)));
        Check.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(active.AsSpan(6)));
        var entry = session.Snapshot.Get<LocalAssetsSnapshot>()!.Receipts[LocalDungeonSettlementRules.EntryKey(run)];
        var frozen = session.Snapshot.Get<LocalDungeonSettlementState>()!;
        Check.True(frozen.Current(session.Snapshot.Get<LocalAccountSnapshot>()!, cleared) && !frozen.ResultSent);
        int confirmations = sent.Count(p => p.Class == 0 && p.Opcode == 115);
        if (moveBeforeKill)
        {
            Check.Equal(moveSequence, cleared.LastLayerSequence!.Value);
            var layerPacket = sent.Single(p => p.Class == 0 && p.Opcode == 29 && p.Sequence == moveSequence);
            Check.Equal((byte)77, layerPacket.Body[13]);
            Check.True(cleared.PendingWisdomLayer is null && cleared.InCinematicLayer && cleared.Phase == LocalDungeonPhase.Loading);
        }
        else
            Check.Equal("LocalDungeonRoomStarted", await Send(45, move));
        Check.Equal("LocalDungeonLoaded", await Send(37, new byte[8]));
        var ending = session.Snapshot.Get<LocalDungeonState>()!;
        Check.Equal(655572u, ending.Scene!.MapId);
        Check.True(frozen.Current(session.Snapshot.Get<LocalAccountSnapshot>()!, ending));
        Check.Equal(frozen, session.Snapshot.Get<LocalDungeonSettlementState>()!);
        Check.Equal(confirmations, sent.Count(p => p.Class == 0 && p.Opcode == 115));
        Check.Equal("LocalDungeonRejected", await Send(45, move));
        Check.Equal("Client110QuestsProgressed", await Send(33, new PacketWriter(9).U16(33).U16(7904).U32(0).U8(0).Bytes()));
        Check.Equal("Client110QuestsCompleted", await Send(34, new PacketWriter(10).U16(34).U16(7904).U16(ushort.MaxValue).U16(1).U16(ushort.MaxValue).Bytes()));
        Check.True(session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Quests.Cleared.ContainsKey(7904));
        Check.Equal("LocalDungeonSettlementEntryReplay", await Send(117, confirm));
        Check.Equal(entry.Input, session.Snapshot.Get<LocalAssetsSnapshot>()!.Receipts[LocalDungeonSettlementRules.EntryKey(run)].Input);
        Check.Equal(1, sent.Count(p => p.Class == 0 && p.Opcode == 31));
        var score = new byte[49]; score[3] = 1; score[10] = 88;
        Check.Equal("LocalDungeonSettlementCompleted", await Send(46, score));
        Check.Equal("LocalDungeonRejected", await Send(45, move));
        long revision = session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Revision;
        Check.Equal("LocalDungeonSettlementResultReplay", await Send(46, score));
        Check.Equal(revision, session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Revision);
        await Send(69, []); await Send(70, []);
        Check.Equal("LocalDungeonSettlementExited", await Send(72, [1, 2, 1]));
        Check.Equal(LocalDungeonPhase.Idle, session.Snapshot.Get<LocalDungeonState>()!.Phase);
        Check.True(session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Quests.Cleared.ContainsKey(7904));
    }

    private static Task OtherLayerShapesUnchanged()
    {
        var friendly = ParseLibrary(secret: "[ai character]\n6111 420 250 0 `[character]` `[normal]` 0 0\n[/ai character]\n");
        var friendlyBoss = friendly.Rooms.Single(room => room.MapId == 655566);
        Check.True(friendlyBoss.CinematicLayer!.Monsters.IsEmpty, "Friendly-only AIC layers must stay non-combat");
        Check.True(!LocalWisdomStory.Layer(friendly, friendlyBoss));

        const string monsterBossLayer = "[monster]\n69715 1 0 400 240 0 1 1 `[fixed]` `[boss]`\n[/monster]\n";
        var monsterLayer = ParseLibrary(secret: monsterBossLayer);
        var monsterBoss = monsterLayer.Rooms.Single(room => room.MapId == 655566);
        Check.Equal(1, monsterBoss.CinematicLayer!.Monsters.Length);
        Check.True(monsterBoss.CinematicLayer.Monsters[0] is { Code: 69715, Type: 3, Dummy: false, BlocksRoom: true, AiScriptIndex: null });
        return Task.CompletedTask;
    }

    private static LocalDungeonDeathCommand PlayerKill(ushort actor, ushort playerId)
    {
        byte[] body = new byte[74 + 14];
        BinaryPrimitives.WriteUInt32LittleEndian(body, actor);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(4), playerId);
        body[30] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(31), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(33), playerId);
        return new LocalDungeonDeathCommand(actor, playerId, [.. body]);
    }

    private sealed class QuestCatalog(LocalQuestDefinition quest) : ILocalQuestCatalog
    {
        public LocalQuestDefinition? Get(ushort id) => id == quest.Id ? quest : null;
        public ImmutableArray<LocalQuestDefinition> All => [quest];
        public uint ExperienceReward(LocalQuestDefinition q, byte level) => 0;
    }

    private sealed class TownRoutes : ILocalTownRoutes
    {
        public bool IsRoom(ushort town, ushort area) => false;
        public bool AllowsPosition(ushort town, ushort area, byte level, ushort x, ushort y) => true;
        public bool AllowsTransition(LocalTownPoint from, LocalTownPoint to, byte level) => true;
        public LocalTownPoint? RoomExit(ushort town, ushort area, byte level) => null;
        public int? DungeonGate(ushort town, ushort area) => 186;
    }

    private sealed class DungeonCatalog(LocalDungeonDefinition definition) : ILocalDungeonCatalog
    {
        public ImmutableArray<uint> Available(int gate, byte level) => [definition.Id];
        public LocalDungeonDefinition? Get(int gate, uint id, byte level) => id == definition.Id ? definition : null;
    }

    private sealed class ExpCatalog : ILocalDungeonExperienceCatalog
    {
        public string Hash { get; } = new('E', 64);
        public uint Reward(uint monsterLevel, uint playerLevel, uint type, decimal multiplier) => 10;
    }

    private sealed class ProgressionCatalog : ILocalProgressionCatalog
    {
        public byte EffectiveMaxLevel => 110;
        public long ThresholdForNext(byte level) => level >= 110 ? 0 : 1_000_000;
        public ushort SkillPointsAtLevel(byte level) => 0;
        public LocalCharacterStats Growth(byte job, byte level, byte growType, LocalCharacterStats saved) => saved;
    }

    private sealed record SeedRunOutcome(LocalAccountSnapshot Account, LocalAssetsSnapshot Assets, LocalDungeonState Run) : IModuleOutcome
    {
        public string Status => "SeedRun";
        public ImmutableArray<IModuleState> StateChanges => [Account, Assets, Run];
    }
}

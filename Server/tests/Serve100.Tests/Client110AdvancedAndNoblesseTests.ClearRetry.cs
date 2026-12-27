using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110AdvancedAndNoblesseTests
{
    internal static async Task CardClearExit(uint dungeon)
    {
        var now = new DateTimeOffset(2026, 12, 30, 21, 59, 59, TimeSpan.Zero);
        long week = Client110AdvancedDungeonWeeklyRules.CurrentWeek(now);
        foreach (ushort exit in new ushort[] { 42, 72 })
        {
            await using var session = new GameSession(32, new SeedExecutor());
            var hero = MakeTestCharacter(110, 140, 2);
            var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 1,
                LocalEntryPhase.TownReady, [hero], hero);
            var room = new LocalDungeonRoom(0, 0, 400004388, []);
            var definition = new LocalDungeonDefinition(dungeon, 110, 0, 0, 0, room) { Rooms = [room], ResourceHash = SampleHash };
            var run = new LocalDungeonState(session.Id, 1, hero.Id, LocalDungeonPhase.Ready, 323, [dungeon], definition)
                { RunId = Guid.NewGuid(), Room = room, DungeonCleared = true };
            await session.SubmitAsync(new SeedStateCommand(account,
                new LocalAssetsSnapshot(session.Id, 1, hero.Id, hero.Revision, []), run));
            var store = new BoardProbe.BoardStore { WeeklyFault = "before" };
            var ctx = new RouteContext(session, (_, _) => ValueTask.CompletedTask, (_, _) => ValueTask.CompletedTask)
                { ChannelId = 1, Client110Bridge = true };
            var inner = new DelegateHandler(async (packet, _) =>
            {
                if (packet.Opcode == 42 || packet.Opcode == 72 && packet.Body[0] == 1)
                {
                    await session.SubmitAsync(new SeedStateCommand(LocalDungeonState.Empty));
                    return new RouteResult("LocalDungeonReturned");
                }
                return new RouteResult("LocalDungeonCombatReplay");
            });
            var handlers = Client110AdvancedDungeonModule.Routes(
                new ushort[] { 39, 42, 72 }.Select(op => new KeyValuePair<RouteKey, IFrameHandler>(
                    new(TransportKind.Game, PacketDirection.ClientToServer, 1, op), inner)), clock: () => now, advancedStore: store)
                .ToDictionary(row => row.Key.Opcode, row => row.Value);
            async Task Send(ushort op, byte[] body) => await handlers[op].HandleAsync(
                new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, op, 1, false, body, body), ctx, default);
            await Check.ThrowsAsync<IOException>(() => Send(39, []));
            await Send(72, [2, 2, 0]);
            Check.Equal(0, (await store.ReadWeeklyAsync(account.Account, default)).ByCharacter.Count);
            store.WeeklyFault = "before";
            byte[] body = exit == 42 ? [] : [1, 2, 0];
            await Check.ThrowsAsync<IOException>(() => Send(exit, body));
            Check.Equal(run.RunId, session.Snapshot.Get<LocalDungeonState>()!.RunId);
            now = now.AddSeconds(1);
            await Send(exit, body);
            Check.Equal(LocalDungeonPhase.Idle, session.Snapshot.Get<LocalDungeonState>()!.Phase);
            var saved = await store.ReadWeeklyAsync(account.Account, default);
            Check.Equal((byte)1, Client110AdvancedDungeonWeeklyRules.ReadUsage(saved, week, hero.Id, dungeon).RewardUsed);
            Check.Equal((byte)0, Client110AdvancedDungeonWeeklyRules.ReadUsage(saved, week + 1, hero.Id, dungeon).RewardUsed);
            now = now.AddSeconds(-1);
        }
    }

    private static ushort ClearPanelNotice(uint dungeon) => dungeon switch
    {
        Client110AdvancedDungeonModule.DcodDungeonId => Client110AdvancedDungeonPackets.DcodInfoNoticeOpcode,
        Client110AdvancedDungeonModule.WhiteCloudValleyDungeonId => Client110AdvancedDungeonPackets.WhiteCloudValleyInfoNoticeOpcode,
        Client110AdvancedDungeonModule.SolidarisDungeonId => Client110AdvancedDungeonPackets.SolidarisInfoNoticeOpcode,
        Client110AdvancedDungeonModule.NoblesseSemiDungeonId => Client110AdvancedDungeonPackets.NoblesseSemiInfoNoticeOpcode,
        Client110AdvancedDungeonModule.MeisterPhase2DungeonId => Client110AdvancedDungeonPackets.MeisterInfoNoticeOpcode,
        _ => throw new ArgumentOutOfRangeException(nameof(dungeon))
    };

    internal static async Task CheckClearUsage(uint dungeon, string fault)
    {
        ushort notice = fault == "grid" ? Client110AdvancedDungeonPackets.MeisterClearedGridsNoticeOpcode : ClearPanelNotice(dungeon);
        await using var session = new GameSession(64, new SeedExecutor());
        var hero = MakeTestCharacter(110, 140, 2);
        var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 1,
            LocalEntryPhase.TownReady, [hero], hero);
        var room = new LocalDungeonRoom(0, 0, 400004388, [new(407003879, 110, 3)]);
        var definition = new LocalDungeonDefinition(dungeon, 110, 0, 0, 0, room)
        { Rooms = [room], ResourceHash = SampleHash };
        // This test starts at the already committed clear and exercises its projection failure/retry boundary.
        var run = new LocalDungeonState(session.Id, 1, hero.Id, LocalDungeonPhase.Ready, 323, [definition.Id], definition)
        {
            RunId = Guid.NewGuid(), Room = room, ActorFirst = 402, DungeonCleared = true,
            DeadActors = ImmutableHashSet.Create<ushort>(402)
        };
        await session.SubmitAsync(new SeedStateCommand(account,
            new LocalAssetsSnapshot(session.Id, 1, hero.Id, hero.Revision, []), run));

        int results = 0;
        var context = new RouteContext(session, (raw, _) =>
        {
            var packet = PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient);
            if (packet.Class == 0 && packet.Opcode == notice && ++results == 1 && fault is "notice" or "grid")
                throw new IOException("Injected notification failure");
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { ChannelId = 1, Client110Bridge = true };
        var inner = new DelegateHandler((_, _) => ValueTask.FromResult(new RouteResult("LocalDungeonCombatReplay")));
        var now = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        var weeklyStore = new BoardProbe.BoardStore { WeeklyFault = fault };
        long week = Client110AdvancedDungeonWeeklyRules.CurrentWeek(now);
        async Task<byte> ReadRewardUsageAsync() => Client110AdvancedDungeonWeeklyRules.ReadUsage(
            await weeklyStore.ReadWeeklyAsync(account.Account, default),
            week, hero.Id, definition.Id).RewardUsed;
        var routes = Client110AdvancedDungeonModule.Routes(
            [new(new(TransportKind.Game, PacketDirection.ClientToServer, 1, 39), inner)],
            clock: () => now,
            itemTemplates: new FakeMeisterItemTemplates(),
            advancedStore: weeklyStore).ToDictionary(row => row.Key, row => row.Value);
        var handler = routes[new(TransportKind.Game, PacketDirection.ClientToServer, 1, 39)];
        var request = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 39, 1, false, [], []);
        bool failed = false;
        try { await handler.HandleAsync(request, context, default); }
        catch (IOException error) when (error.Message is "Injected notification failure" or "Weekly write refused" or "Weekly reply lost")
        { failed = true; }
        Check.True(failed, $"Fixture must reach the injected {fault} failure");
        Check.Equal((byte)(fault == "before" ? 0 : 1), await ReadRewardUsageAsync());
        if (fault is "before" or "after") Check.Equal(0, results);

        await handler.HandleAsync(request with { Sequence = 2 }, context, default);
        Check.Equal((byte)1, await ReadRewardUsageAsync());
        await handler.HandleAsync(request with { Sequence = 3 }, context, default);
        Check.Equal((byte)1, await ReadRewardUsageAsync());
        Check.Equal(1, results);
        Check.True(session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Mailbox.Mails.IsEmpty,
            "The native reward card owns item delivery");
    }

    private static async Task PartyClearAcrossReset(LocalPartyWorld world, RouteContext lead, RouteContext mate,
        uint dungeon, string fault, ushort? lastHit = null)
    {
        var now = new DateTimeOffset(2026, 12, 30, 21, 59, 59, TimeSpan.Zero);
        uint clearedAt = (uint)now.ToUnixTimeSeconds();
        long week = Client110AdvancedDungeonWeeklyRules.CurrentWeek(now);
        long next = Client110AdvancedDungeonWeeklyRules.CurrentWeek(now.AddSeconds(1));
        Check.True(next != week);
        // Only direct rewards should generate mail in the seed executor.
        var (item, amount) = dungeon switch
        {
            LocalDungeonCombatRules.GaeBolgF4DungeonId => (10341835u, 180u),
            Client110AdvancedClearCards.UnknownForestNormalDungeonId => (10348851u, 1u),
            Client110AdvancedClearCards.UnknownForestEvilDungeonId => (10348852u, 1u),
            _ => (0u, 0u)
        };
        var templates = new Dictionary<uint, LocalItemTemplate>();
        if (item != 0)
            templates.Add(item, new(item, LocalItemKind.Stackable, 121, 176, ushort.MaxValue, 10000, 0, 1, ushort.MaxValue, SampleHash));
        var room = new LocalDungeonRoom(0, 0, dungeon == LocalDungeonCombatRules.GaeBolgF4DungeonId
            ? LocalDungeonCombatRules.GaeBolgPhase4BossMapId : 100008810u, []);
        var def = new LocalDungeonDefinition(dungeon, 110, 0, 0, 0, room) { Rooms = [room], ResourceHash = SampleHash };
        var runId = Guid.NewGuid();
        var store = new BoardProbe.BoardStore();
        var peers = new[] { lead, mate };
        foreach (var peer in peers)
        {
            var session = peer.Session;
            var account = session.Snapshot.Get<LocalAccountSnapshot>()!;
            var actor = account.Selected!;
            var run = new LocalDungeonState(session.Id, account.Epoch, actor.Id,
                LocalDungeonPhase.Ready, 356, [dungeon], def) { RunId = runId, Room = room, DungeonCleared = lastHit is null };
            await session.SubmitAsync(new SeedStateCommand(run,
                new LocalAssetsSnapshot(session.Id, account.Epoch, actor.Id, actor.Revision, [])));
            await store.MutateWeeklyAsync(account.Account, prior =>
                Client110AdvancedDungeonWeeklyRules.RecordEntry(prior, week, actor.Id, dungeon), default);
        }
        async Task VerifyParty(byte booked, bool delivered)
        {
            foreach (var peer in peers)
            {
                var account = peer.Session.Snapshot.Get<LocalAccountSnapshot>()!;
                var actor = account.Selected!;
                var saved = await store.ReadWeeklyAsync(account.Account, default);
                var original = Client110AdvancedDungeonWeeklyRules.ReadUsage(saved, week, actor.Id, dungeon);
                Check.Equal((byte)1, original.EntryUsed);
                Check.Equal(booked, original.RewardUsed);
                Check.Equal((byte)0, Client110AdvancedDungeonWeeklyRules.ReadUsage(saved, next, actor.Id, dungeon).RewardUsed);
                Check.Equal(item == 0 ? (int)booked : 0, original.CardClearRuns?.Count ?? 0);
                if (item == 0 && booked == 1) Check.Equal(runId, original.CardClearRuns!.Single());
                Check.Equal(item == 0 ? 0 : (int)booked, saved.DirectRewards.Length);
                if (item != 0 && booked == 1)
                {
                    var reward = saved.DirectRewards.Single();
                    Check.Equal(runId, reward.RunId);
                    Check.Equal(actor.Id, reward.CharacterId);
                    Check.Equal(dungeon, reward.DungeonId);
                    Check.Equal(week, reward.Week);
                    Check.Equal(clearedAt, reward.CreatedUnix);
                    Check.Equal(new Client110DirectDrop(item, amount), reward.Items.Single());
                    Check.Equal(delivered, reward.Delivered);
                }
                var mailbox = actor.Gameplay.Mailbox;
                int expected = item != 0 && delivered ? 1 : 0;
                Check.Equal(expected, mailbox.DeliveryReceipts.Count);
                Check.Equal(expected, mailbox.Mails.Length);
                if (expected == 1)
                {
                    var asset = mailbox.Mails.Single().Attachments.Single().Asset;
                    Check.Equal(item, asset.Template.TemplateId);
                    Check.Equal(amount, asset.Count);
                }
            }
        }
        store.WeeklyFaultAccount = mate.Session.Snapshot.Get<LocalAccountSnapshot>()!.Account;
        if (lastHit is { } opcode)
        {
            await PartyLastHit(world, peers, store, new DictItemTemplates(templates), now, opcode, fault == "before", VerifyParty);
            return;
        }

        var inner = new DelegateHandler((_, _) => ValueTask.FromResult(new RouteResult("LocalDungeonCombatReplay")));
        var key = new RouteKey(TransportKind.Game, PacketDirection.ClientToServer, 1, 39);
        var handler = Client110AdvancedDungeonModule.Routes([new(key, inner)],
            parties: world, advancedStore: store, clock: () => now, itemTemplates: new DictItemTemplates(templates))
            .Single(row => row.Key == key).Value;
        store.WeeklyFault = fault;
        var request = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 39, 1, false, [], []);
        await Check.ThrowsAsync<IOException>(async () => { await handler.HandleAsync(request, lead, default); });
        await VerifyParty(fault == "before" ? (byte)0 : (byte)1, delivered: false);
        now = now.AddSeconds(1);
        await handler.HandleAsync(request with { Sequence = 2 }, mate, default);
        await VerifyParty(1, delivered: true);
        await handler.HandleAsync(request with { Sequence = 3 }, lead, default);
        await VerifyParty(1, delivered: true);
    }

    private static async Task PartyLastHit(LocalPartyWorld world, RouteContext[] peers, BoardProbe.BoardStore store,
        DictItemTemplates templates, DateTimeOffset now, ushort opcode, bool refuse, Func<byte, bool, Task> verifyParty)
    {
        const ushort actor = 1;
        ushort combat = opcode == 39 ? (ushort)38 : (ushort)115;
        byte[] body = opcode == 39
            ? new PacketWriter(70).U32(actor).U16(301).Raw(new byte[64]).Bytes()
            : new PacketWriter(39).U16(301).U16(actor).Raw(new byte[35]).Bytes();
        var request = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, 1, false, body, body);
        var sent = new List<WirePacket>();
        var sender = peers[0] with
        {
            SendAsync = (raw, _) =>
            {
                var frame = PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient);
                sent.Add(frame);
                if (!refuse && frame.Sequence == 2)
                    throw new IOException("Lost the first combat reply");
                return ValueTask.CompletedTask;
            }
        };
        // The inner combat operation commits both party mirrors, then sends the death and clear notices.
        var inner = new DelegateHandler(async (packet, context) =>
        {
            bool finishing = packet.Sequence != 1;
            if (finishing)
            {
                foreach (var peer in peers)
                {
                    var run = peer.Session.Snapshot.Get<LocalDungeonState>()!;
                    if (!run.DungeonCleared)
                        await peer.Session.SubmitAsync(new SeedStateCommand(run with
                        {
                            DungeonCleared = true, DeadActors = run.DeadActors.Add(actor), ClearElapsedMilliseconds = 10000
                        }));
                }
            }
            byte[] notice = opcode == 39 ? Client110DungeonPackets.DropsN38(actor)
                : finishing ? LocalDungeonSettlementPackets.BossConfirmed(actor) : LocalDungeonSettlementPackets.ObjectConfirmed(actor);
            await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0, combat, packet.Sequence, notice), default);
            if (finishing)
                await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0, 31, packet.Sequence,
                    Client110DungeonPackets.DungeonClearedNoticeN31()), default);
            return new RouteResult("LocalDungeonCombatAccepted");
        });
        var key = new RouteKey(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode);
        var handler = Client110AdvancedDungeonModule.Routes([new(key, inner)], parties: world, advancedStore: store,
            clock: () => now, itemTemplates: templates).Single(row => row.Key == key).Value;
        await handler.HandleAsync(request, sender, default);
        Check.Equal(combat, sent.First().Opcode);
        await verifyParty(0, false);
        sent.Clear();

        if (refuse) store.WeeklyFault = "before";
        await Check.ThrowsAsync<IOException>(async () => { await handler.HandleAsync(request with { Sequence = 2 }, sender, default); });
        if (refuse)
        {
            Check.Equal(0, sent.Count);
            await verifyParty(0, false);
            now = now.AddSeconds(1);
            await handler.HandleAsync(request with { Sequence = 3 }, sender, default);
            Check.Equal(combat, sent[0].Opcode);
            Check.Equal((ushort)31, sent[1].Opcode);
            await verifyParty(1, true);
            return;
        }

        Check.Equal(combat, sent.Single().Opcode);
        await verifyParty(1, false);
        uint dungeon = sender.Session.Snapshot.Get<LocalDungeonState>()!.Definition!.Id;
        if (Client110AdvancedClearCards.SupportsClearCards(dungeon))
        {
            // The other peer can finish the interrupted combat, including the end panel, once.
            var mate = peers[1] with { SendAsync = sender.SendAsync };
            await handler.HandleAsync(request with { Sequence = 3 }, mate, default);
            await handler.HandleAsync(request with { Sequence = 4 }, sender, default);
            Check.Equal(1, sent.Count(frame => frame.Opcode == ClearPanelNotice(dungeon)));
            await verifyParty(1, false);
        }
        // Rebuild the host module with the saved account records, losing all run caches.
        var townKey = new RouteKey(TransportKind.Game, PacketDirection.ClientToServer, 1, 35);
        var town = new DelegateHandler((_, _) => ValueTask.FromResult(new RouteResult("TownReady")));
        var fresh = Client110AdvancedDungeonModule.Routes([new(townKey, town)], advancedStore: store,
            clock: () => now.AddSeconds(1), itemTemplates: templates).Single(row => row.Key == townKey).Value;
        foreach (var peer in peers)
        {
            await peer.Session.SubmitAsync(new SeedStateCommand(LocalDungeonState.Empty));
            var sync = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 35, 3, false, [], []);
            await fresh.HandleAsync(sync, peer, default);
            await fresh.HandleAsync(sync with { Sequence = 4 }, peer, default);
        }
        await verifyParty(1, true);
    }

    internal static async Task AdvancedClearCardSkipAndAutoFreeCardEmitN261()
    {
        var now = new DateTimeOffset(2026, 12, 5, 13, 0, 0, TimeSpan.Zero);
        var clock = new TestSettlementClock(now);
        // 1. 机械七战神 2 阶段 (400001392) / 毁坏的寂静城 (100002627) / 贵族机要：暮色 (100003315)
        //    PVF 声明 [result board] 0 + [set enable eplp button] (0=0,1=0,2=1)：
        //    C1426 必须返回 Allowed -> N261([9]) 以解锁 ResultUI+0x1488 并点亮 F12 返回城镇！
        foreach (uint dungeonId in new[]
        {
            Client110AdvancedClearCards.MeisterPhase2DungeonId,
            Client110AdvancedClearCards.DcodDungeonId,
            Client110AdvancedClearCards.NoblesseSemiDungeonId
        })
        {
            var (status, rechallenge, n261Bytes) = await RunCardSkipAsync(dungeonId, clock);
            Check.Equal(LocalDungeonSettlementStatus.CardSkipObserved, status);
            Check.Equal(LocalDungeonRechallengeStatus.Allowed, rechallenge);
            Check.Equal(1, n261Bytes.Length);
            Check.Equal((byte)9, n261Bytes[0]);
        }

        // 2. 白云溪谷 (100003312) / 索利达里斯 (100003318) 仅允许返回城镇：
        //    C1426 必须返回 EntryCostUnavailable -> N261([5])！
        foreach (uint dungeonId in new[]
        {
            Client110AdvancedClearCards.WhiteCloudValleyDungeonId,
            Client110AdvancedClearCards.SolidarisDungeonId
        })
        {
            var (status, rechallenge, n261Bytes) = await RunCardSkipAsync(dungeonId, clock);
            Check.Equal(LocalDungeonSettlementStatus.CardSkipObserved, status);
            Check.Equal(LocalDungeonRechallengeStatus.EntryCostUnavailable, rechallenge);
            Check.Equal(1, n261Bytes.Length);
            Check.Equal((byte)5, n261Bytes[0]);
        }

        // 3. 普通白图（如 100003306）C1426 保持 Rechallenge=null（100 级与普通本零回归）
        var (plainStatus, plainRechallenge, plainN261) = await RunCardSkipAsync(100003306u, clock);
        Check.Equal(LocalDungeonSettlementStatus.CardSkipObserved, plainStatus);
        Check.Equal((LocalDungeonRechallengeStatus?)null, plainRechallenge);
        Check.Equal(0, plainN261.Length);

        // 4. 超时自动翻牌 (AutoFreeCard) 110CN 投影必须补发 N261([9])（修复寂静城/机械七战神超时翻牌卡死）
        {
            var room = new LocalDungeonRoom(0, 0, 100003670u, [new(407003879, 110, 3)]);
            var definition = new LocalDungeonDefinition(Client110AdvancedClearCards.DcodDungeonId, 110, 0, 0, 0, room)
            { Rooms = [room], ResourceHash = SampleHash, DisableClearReward = false, UsesOrdinaryRewards = true };
            var hero = MakeTestCharacter(110, 140, 2);
            var runId = Guid.NewGuid();
            var run = new LocalDungeonState(Guid.NewGuid(), 1, hero.Id, LocalDungeonPhase.Ready, 328, [definition.Id], definition)
            {
                RunId = runId, Room = room, ActorFirst = 402, DungeonCleared = true,
                DeadActors = ImmutableHashSet.Create<ushort>(402)
            };
            var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, run.Owner, 1, LocalEntryPhase.TownReady, [hero], hero);
            var assets = new LocalAssetsSnapshot(run.Owner, 1, hero.Id, hero.Revision, []);
            var settlement = new LocalDungeonSettlementState(run.Owner, 1, hero.Id, runId, 402, ResultSent: true, LayoutSent: true, EmptyCardRevealed: true);
            var outcome = new LocalDungeonSettlementOutcome(LocalDungeonSettlementStatus.FreeCard, account, run, settlement, assets, null, true)
            {
                Rechallenge = LocalDungeonSettlementRules.Rechallenge(hero, assets, definition, now)
            };
            Check.Equal(LocalDungeonRechallengeStatus.Allowed, outcome.Rechallenge);

            await using var session = new GameSession(64, new SeedExecutor());
            var frames = new List<WirePacket>();
            var records = new List<string>();
            var ctx = new RouteContext(session, (raw, _) =>
            {
                frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (name, detail) =>
            {
                records.Add($"{name}:{detail}");
                return ValueTask.CompletedTask;
            }) { Client110Bridge = true };
            await Client110DungeonModule.ProjectFreeCardAsync(outcome, ctx, 0, default);
            await Client110DungeonModule.SendRechallengeIfPresentAsync(outcome, ctx, 0, default);
            var n261 = frames.Single(p => p.Class == 0 && p.Opcode == LocalDungeonSettlementPackets.RechallengeNotification);
            Check.Equal(1, n261.Body.Length);
            Check.Equal((byte)9, n261.Body[0]);
            Check.True(records.Any(r => r.StartsWith("Client110DungeonSettlementRechallenge:", StringComparison.Ordinal) && r.Contains("state=9")),
                "N261 emission should record structured diagnostic event");
        }
    }

    private static async Task<(LocalDungeonSettlementStatus Status, LocalDungeonRechallengeStatus? Rechallenge, byte[] N261Bytes)>
        RunCardSkipAsync(uint dungeonId, TimeProvider clock)
    {
        var hero = MakeTestCharacter(110, 140, 2);
        var store = new LocalPartyDungeonCoordinatorTests.MemoryStore();
        var executor = new LocalDungeonSettlementExecutor(store, store, new SeedExecutor(), timeProvider: clock);
        await using var session = new GameSession(64, executor);
        var room = new LocalDungeonRoom(0, 0, 400004388u, [new(407003879, 110, 3)]);
        var definition = new LocalDungeonDefinition(dungeonId, 110, 0, 0, 0, room)
        { Rooms = [room], ResourceHash = SampleHash, DisableClearReward = false, UsesOrdinaryRewards = true };
        var account = new LocalAccountSnapshot(LocalAccountSnapshot.LocalAccount, session.Id, 1, LocalEntryPhase.TownReady, [hero], hero);
        var assets = new LocalAssetsSnapshot(session.Id, 1, hero.Id, hero.Revision, []);
        store.Accounts[account.Account] = new(account, assets);
        var runId = Guid.NewGuid();
        var run = new LocalDungeonState(session.Id, 1, hero.Id, LocalDungeonPhase.Ready, 323, [dungeonId], definition)
        {
            RunId = runId, Room = room, ActorFirst = 402, DungeonCleared = true,
            DeadActors = ImmutableHashSet.Create<ushort>(402)
        };
        var settlement = new LocalDungeonSettlementState(session.Id, 1, hero.Id, runId, 402, ResultSent: true, LayoutSent: true, EmptyCardRevealed: true);
        await session.SubmitAsync(new SeedStateCommand(account, assets, run, settlement));

        var response = await session.SubmitAsync(new LocalDungeonCardSkipCommand());
        var outcome = (LocalDungeonSettlementOutcome)response.Outcome!;
        var frames = new List<WirePacket>();
        var ctx = new RouteContext(session, (raw, _) =>
        {
            frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        var req = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 1426, 7, false, [], []);
        await Client110DungeonModule.ProjectSettlementAsync(req, new LocalDungeonCardSkipCommand(), outcome, ctx, null, default);
        var n261 = frames.FirstOrDefault(p => p.Class == 0 && p.Opcode == LocalDungeonSettlementPackets.RechallengeNotification);
        return (outcome.Result, outcome.Rechallenge, n261?.Body ?? []);
    }

    private sealed class TestSettlementClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

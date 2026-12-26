using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EndgameEntryCostTests
{
    private static readonly DateTimeOffset AdvancedNow = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private static (LocalAccountSnapshot Account, LocalAssetsSnapshot Assets) AdvancedMember(
        Guid sessionId, ushort id, uint ticketId)
    {
        var (account, empty) = CreateAccountAndAssets(sessionId, id, "Player" + id, 156, []);
        var character = account.Selected! with
        {
            Town = 168, Area = 5,
            Stats = new(account.Selected!.Stats.Values.SetItem("fame", 60000L))
        };
        account = account with { Account = "cloud:" + id, Selected = character, Characters = [character] };
        var assets = LocalAssetMutations.PlanChange(account, empty, [], [new(MakeStackable(ticketId, 100), 3, new(0, 0))], new());
        return (account, MaterializeSeedItems(assets));
    }

    private static RouteContext AdvancedContext(GameSession session, List<RouteContext> peers, int channel = 1) =>
        new(session, (_, _) => ValueTask.CompletedTask, (_, _) => ValueTask.CompletedTask)
        {
            ChannelId = channel, Client110Bridge = true, OnlinePeers = () => peers,
            TrySendBatch = (_, current) => current()
        };

    private static async Task SoloNoblesseStart()
    {
        var assets = new Client110BakalRaidTests.InMemoryBakalMailStore();
        var store = new InMemoryClient110AdvancedDungeonStore();
        var templates = new SimpleItemTemplates();
        var executor = new LocalCommerceExecutor(assets, new Client110BakalRaidTests.DummyCommerceCatalog(),
            templates, new FoundationExecutor(), clock: () => AdvancedNow);
        await using var session = new GameSession(32, new SeededExecutor(executor));
        var (account, bag) = AdvancedMember(session.Id, 3001, 110);
        var channel = new LocalChannelState(LocalChannelKind.SpecialLobby, Ready: true,
            Position: new LocalTownPoint(141, 2, 25, 218, 0)) { SpecialChannelId = 80, SelectionGeneration = 1 };
        var ctx = AdvancedContext(session, [], 80);
        async Task Seed(ushort fatigue)
        {
            var hero = account.Selected! with
            {
                Town = 141, Area = 2, Gameplay = account.Selected!.Gameplay with
                {
                    Progression = account.Selected.Gameplay.Progression with { Fatigue = fatigue }
                }
            };
            var current = account with { Selected = hero, Characters = [hero] };
            assets.Seed(current, bag);
            await session.SubmitAsync(new SeedSnapshotCommand(current, bag, channel));
        }
        Dictionary<ushort, IFrameHandler> Routes() => Client110NoblesseCodeModule.Routes(
            [], () => AdvancedNow, itemTemplates: templates, advancedStore: store)
            .ToDictionary(p => p.Key.Opcode, p => p.Value);
        var routes = Routes();
        ValueTask<RouteResult> Send(ushort op, ushort seq) => routes[op].HandleAsync(Packet(op, seq, []), ctx, default);
        async Task<byte> Entries() => Client110AdvancedDungeonWeeklyRules.ReadUsage(
            await store.ReadWeeklyAsync(account.Account, default), Client110AdvancedDungeonWeeklyRules.CurrentWeek(AdvancedNow),
            account.Selected!.Id, Client110AdvancedDungeonWeeklyRules.NoblesseBoardFinalDungeonId).EntryUsed;

        await Seed(0);
        Check.Equal("Client110NoblesseStartRejected", (await Send(1996, 1)).Outcome);
        Check.Equal("Client110NoblesseRejected", (await Send(1997, 2)).Outcome);
        Check.False((await store.ReadNoblesseAsync(account.Account, default)).BoardInitialized);
        Check.Equal((byte)0, await Entries());
        Check.Equal(0, assets.CurrentAssets.Receipts.Count);
        await Seed(156);
        Check.Equal("Client110NoblesseStarted", (await Send(1996, 3)).Outcome);
        var saved = await store.ReadNoblesseAsync(account.Account, default);
        Check.True(saved.BoardInitialized && saved.RewardRunId != Guid.Empty && saved.Areas.Length == 48);
        Check.Equal("Client110NoblesseRejected", (await Send(1996, 4)).Outcome);
        routes = Routes();
        Check.Equal("Client110NoblesseRejoined", (await Send(1997, 5)).Outcome);
        Check.Equal(saved.RewardRunId, (await store.ReadNoblesseAsync(account.Account, default)).RewardRunId);
        Check.Equal((byte)1, await Entries());
        Check.Equal(1, assets.CurrentAssets.Receipts.Count);
        Check.Equal((ushort)96, assets.Account.Selected!.Gameplay.Progression.Fatigue);
    }

    private static async Task DuplicateAdvancedStart()
    {
        foreach (var (opcode, ticket) in new (ushort, uint)[]
            { (2129, 10347350), (2131, 10347350), (1986, 10345575), (2007, 10345569), (2083, 10345563) })
        {
            var store = new Client110BakalRaidTests.InMemoryBakalMailStore();
            var templates = new SimpleItemTemplates();
            templates.Add(MakeStackable(ticket, 100));
            var executor = new LocalCommerceExecutor(store, new Client110BakalRaidTests.DummyCommerceCatalog(),
                templates, new FoundationExecutor(), clock: () => AdvancedNow);
            await using var session = new GameSession(32, new SeededExecutor(executor));
            var (account, before) = AdvancedMember(session.Id, 3001, ticket);
            store.Seed(account, before);
            await session.SubmitAsync(new SeedSnapshotCommand(account, before, null));
            var ctx = AdvancedContext(session, []);
            var routes = Client110AdvancedDungeonModule.Routes([], () => AdvancedNow, templates, startCountdownMs: 3000)
                .ToDictionary(p => p.Key.Opcode, p => p.Value);
            ValueTask<RouteResult> Send(ushort op, ushort seq) => routes[op].HandleAsync(Packet(op, seq, []), ctx, default);
            Check.True((await Send(opcode, 1)).Outcome.EndsWith("Started", StringComparison.Ordinal));
            var first = store.CurrentAssets;
            Check.Equal(2u, CountItem(first, ticket));
            Check.Equal("Client110AdvancedStartRejected", (await Send(opcode, 2)).Outcome);
            Check.True(ReferenceEquals(first, store.CurrentAssets));
            Check.Equal(1, first.Receipts.Count);
            Check.Equal("Client110SemiRaidAborted", (await Send(1735, 3)).Outcome);
            Check.True((await Send(opcode, 4)).Outcome.EndsWith("Started", StringComparison.Ordinal));
            Check.Equal(1u, CountItem(store.CurrentAssets, ticket));
            Check.Equal(2, store.CurrentAssets.Receipts.Count);
            await Send(1735, 5);
        }
    }

    private static async Task CountdownDelivery(ushort failedOpcode, bool reselect)
    {
        const uint ticket = 10347350;
        var store = new Client110BakalRaidTests.InMemoryBakalMailStore();
        var templates = new SimpleItemTemplates();
        templates.Add(MakeStackable(ticket, 100));
        var executor = new LocalCommerceExecutor(store, new Client110BakalRaidTests.DummyCommerceCatalog(),
            templates, new FoundationExecutor(), clock: () => AdvancedNow);
        await using var session = new GameSession(32, new SeededExecutor(executor));
        var (account, before) = AdvancedMember(session.Id, 3001, ticket);
        store.Seed(account, before);
        var channel = new LocalChannelState(LocalChannelKind.Town) { SelectionGeneration = 1 };
        await session.SubmitAsync(new SeedSnapshotCommand(account, before, channel));
        var weekly = new InMemoryClient110AdvancedDungeonStore();
        var completed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new List<ushort>();
        var ctx = AdvancedContext(session, []) with
        {
            SendAsync = async (frame, token) =>
            {
                var p = PacketCodec.Decode(frame, TransportKind.Game, PacketDirection.ServerToClient);
                if (p.Sequence != 1 || p.Opcode is not (2129 or 2422)) return;
                sent.Add(p.Opcode);
                if (reselect && p.Opcode == (failedOpcode == 0 ? 2129 : failedOpcode))
                    await session.SubmitAsync(new SeedSnapshotCommand(session.Snapshot.Get<LocalAccountSnapshot>()!,
                        store.CurrentAssets, channel with { SelectionGeneration = 2 }), token);
                if (p.Opcode == failedOpcode) throw new IOException("Start delivery failed");
            },
            RecordResultAsync = (status, _) =>
            {
                if (status.StartsWith("Client110AdvancedCountdown", StringComparison.Ordinal)) completed.TrySetResult(status);
                return ValueTask.CompletedTask;
            }
        };
        var routes = Client110AdvancedDungeonModule.Routes([], () => AdvancedNow, templates, advancedStore: weekly, startCountdownMs: 10)
            .ToDictionary(p => p.Key.Opcode, p => p.Value);
        ValueTask<RouteResult> Send(ushort op, ushort seq) => routes[op].HandleAsync(Packet(op, seq, []), ctx, default);
        if (failedOpcode == 0)
            Check.True((await Send(2129, 1)).Outcome.EndsWith("Started", StringComparison.Ordinal));
        else
        {
            await Check.ThrowsAsync<IOException>(() => Send(2129, 1).AsTask());
            Check.True(sent.SequenceEqual(failedOpcode == 2129 ? new ushort[] { 2129 } : new ushort[] { 2129, 2422 }));
        }
        // The fixture has no dungeon executor. A still-current owner must reach the normal manual entry fallback.
        Check.Equal(reselect ? "Client110AdvancedCountdownRetired" : "Client110AdvancedCountdownAutoEntryFallback",
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        if (!reselect)
        {
            Check.Equal("Client110AdvancedStartRejected", (await Send(2129, 2)).Outcome);
            Check.Equal("Client110SemiRaidAborted", (await Send(1735, 3)).Outcome);
        }
        async Task<byte> Entries() => Client110AdvancedDungeonWeeklyRules.ReadUsage(
            await weekly.ReadWeeklyAsync(account.Account, default), Client110AdvancedDungeonWeeklyRules.CurrentWeek(AdvancedNow),
            account.Selected!.Id, Client110AdvancedDungeonWeeklyRules.WhiteCloudValleyDungeonId).EntryUsed;
        Check.Equal((byte)1, await Entries());
        Check.Equal(1, store.CurrentAssets.Receipts.Count);
        Check.Equal(2u, CountItem(store.CurrentAssets, ticket));
        Check.True(session.Snapshot.Get<LocalDungeonState>() is null or { Phase: LocalDungeonPhase.Idle });
        Check.True((await Send(2129, 4)).Outcome.EndsWith("Started", StringComparison.Ordinal));
        Check.Equal((byte)2, await Entries());
        Check.Equal(1u, CountItem(store.CurrentAssets, ticket));
        await Send(1735, 5);
    }

    private static Task SharedAdvancedStart() => CheckAdvancedParty(false);
    private static Task CanceledAdvancedStart() => CheckAdvancedParty(true);

    private static async Task CheckAdvancedParty(bool cancel, ushort opcode = 2007)
    {
        uint ticket = opcode == 2131 ? 10347350u : 10345569u;
        string kind = opcode switch
        {
            2042 => "Legion", Client110AdvancedDungeonPackets.GaeBolgStartOpcode => "GaeBolg",
            2131 => "Solidaris", _ => "Dcod"
        };
        string refusal = opcode == 2042 ? "Client110LegionStartRejected" : "Client110AdvancedStartRejected";
        int channel = opcode == 2042 ? Client110LegionBakalCatalog.Default.Ispins.ChannelType : 1;
        await using var f = await LocalPartyDungeonCoordinatorTests.Fixture.Create(2, channel);
        var contexts = new List<RouteContext>();
        foreach (var p in f.Players)
        {
            var (account, assets) = AdvancedMember(p.Session.Id, p.Identity.Character, ticket);
            f.Store.Accounts[account.Account] = new(account, assets);
            await p.Publish(account, assets);
            contexts.Add(AdvancedContext(p.Session, contexts, channel));
        }
        var routes = (opcode == 2042
            ? Client110LegionPreBakalModule.Routes([], Client110LegionBakalCatalog.Default, false, null,
                clock: () => AdvancedNow, parties: f.World, partyDungeons: f.Coordinator)
            : Client110AdvancedDungeonModule.Routes([], () => AdvancedNow, parties: f.World,
                partyDungeons: f.Coordinator, startCountdownMs: 3000))
            .Where(p => p.Key.Opcode == opcode || p.Key.Opcode == 1735).ToDictionary(p => p.Key.Opcode, p => p.Value);
        byte[] body = opcode == 2042 ? new PacketWriter(17).Raw(new byte[13]).U32(101).Bytes() : [];
        Task<RouteResult> Start(ushort seq, int player = 0, CancellationToken token = default)
            => routes[opcode].HandleAsync(Packet(opcode, seq, body), contexts[player], token).AsTask();
        void CheckBoth(uint count, ushort fatigue, int receipts)
        {
            foreach (var p in f.Players)
            {
                var assets = p.Session.Snapshot.Get<LocalAssetsSnapshot>()!;
                Check.Equal(count, CountItem(assets, ticket));
                Check.Equal(fatigue, p.Account.Selected!.Gameplay.Progression.Fatigue);
                Check.Equal(receipts, assets.Receipts.Count);
                Check.True(LocalItemRules.SameAssets(f.Store.Accounts[p.Account.Account].Assets, assets));
            }
        }

        Check.Equal(refusal, (await Start(1, 1)).Outcome);
        if (cancel)
        {
            using var cts = new CancellationTokenSource();
            f.Store.Prepared = cts.Cancel;
            await Check.ThrowsAsync<OperationCanceledException>(() => Start(2, token: cts.Token));
            f.Store.Prepared = null;
        }
        else
        {
            f.Store.CommitError = new LocalEntryPersistenceException("TestRollback", new IOException());
            Check.Equal($"Client110{kind}StartRejected", (await Start(2)).Outcome);
            f.Store.CommitError = null;
        }
        CheckBoth(3, 156, 0);
        Check.Equal(0, f.Store.Commits);

        var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Store.Preparing = async ct => { preparing.TrySetResult(); await resume.Task.WaitAsync(TimeSpan.FromSeconds(5), ct); };
        var first = Start(3);
        Task<RouteResult> duplicate;
        try
        {
            await preparing.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // C2042 is serialized on the caller's projection gate and completes after Start(3).
            duplicate = Start(4);
            if (opcode != 2042) Check.Equal(refusal, (await duplicate).Outcome);
        }
        finally { resume.TrySetResult(); }
        Check.Equal($"Client110{kind}Started", (await first).Outcome);
        Check.Equal(refusal, (await duplicate).Outcome);
        Check.Equal(refusal, (await Start(5)).Outcome);
        CheckBoth(opcode is 2042 or Client110AdvancedDungeonPackets.GaeBolgStartOpcode ? 3u : 2u,
            opcode == 2131 ? (ushort)156 : (ushort)126, 1);
        Check.Equal(1, f.Store.Commits);
        if (opcode != 2042)
            await routes[1735].HandleAsync(Packet(1735, 6, []), contexts[0], default);
    }
}

internal static partial class LocalPartyDungeonStoreTests
{
    private static async Task AdvancedPartyCosts()
    {
        await using var first = new GameSession(16, new LocalPartyDungeonCoordinatorTests.Publisher());
        await using var second = new GameSession(16, new LocalPartyDungeonCoordinatorTests.Publisher());
        await using var fixture = await Fixture.Create([first.Id, second.Id]);
        await using var world = new LocalPartyWorld();
        var players = new List<LocalPartyDungeonCoordinatorTests.Player>();
        foreach (var session in new[] { first, second })
        {
            var member = fixture.Members.Single(m => m.Account.OwnerGuid == session.Id);
            var player = new LocalPartyDungeonCoordinatorTests.Player(session);
            await player.Publish(member.Account, member.Assets!, new LocalChannelState(LocalChannelKind.Town) { SelectionGeneration = 1 });
            players.Add(player);
        }
        var leader = players[0].Identity;
        Check.True((await world.InviteAsync(leader, players[1].Identity, 1)).Accepted);
        Check.True((await world.AnswerAsync(players[1].Identity, leader.Character, true)).Accepted);
        var coordinator = new LocalPartyDungeonCoordinator(world, fixture.Store, fixture.Store, fixture.Store,
            new LocalPartyDungeonCoordinatorTests.Towns(), new LocalPartyDungeonCoordinatorTests.DungeonCatalog(),
            client110Fame: (_, _, _) => 60000);
        const uint dungeon = Client110AdvancedDungeonWeeklyRules.SolidarisDungeonId;
        var now = DateTimeOffset.UtcNow;
        long week = Client110AdvancedDungeonWeeklyRules.CurrentWeek(now);
        var admission = new Client110PartyEndgameAdmission(world.For(leader)!, dungeon, 36132, now,
            new("adv:test:" + Guid.NewGuid().ToString("N"), "索利达里斯", 30, OptionalTicketIds: [110u]));
        async Task Verify(byte count, bool lastAtLimit = false)
        {
            var cold = fixture.Cold();
            foreach (var p in players)
            {
                var account = await cold.ReadLocalEntryAsync(p.Session.Id, p.Account.Epoch, fixture.Token);
                var assets = await cold.ReadAssetsAsync(account, fixture.Token);
                var weekly = await ((IClient110AdvancedDungeonStore)cold).ReadWeeklyAsync(account.Account, fixture.Token);
                byte used = lastAtLimit && p == players[^1] ? (byte)2 : count;
                Check.Equal(used, Client110AdvancedDungeonWeeklyRules.ReadUsage(weekly, week, p.Identity.Character, dungeon).EntryUsed);
                Check.Equal(used, Client110AdvancedDungeonWeeklyRules.ReadUsage(weekly, week, p.Identity.Character,
                    Client110AdvancedDungeonWeeklyRules.WhiteCloudValleyDungeonId).EntryUsed);
                Check.Equal(10u - count, assets.Items.Single().Count);
                Check.Equal((ushort)(156 - 30 * count), account.Selected!.Gameplay.Progression.Fatigue);
                Check.Equal(count, assets.Receipts.Count);
                Check.Equal(p.Account.Selected!.Revision, account.Selected.Revision);
            }
        }
        await fixture.Sql($"CREATE TRIGGER fail_advanced_member BEFORE UPDATE ON local_entry_characters FOR EACH ROW BEGIN IF OLD.id={players[1].Identity.Character} THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='advanced rollback'; END IF; END");
        try { Check.False((await coordinator.AdmitEndgamePartyAsync(leader, admission, fixture.Token)).Accepted); }
        finally { await fixture.Sql("DROP TRIGGER fail_advanced_member"); }
        await Verify(0);
        // A free-fatigue ticket bypasses the fatigue clock, never the weekly quota clock.
        var crossedWeek = admission with
        {
            Clock = () => now.AddDays(7),
            Cost = admission.Cost with { FreeFatigueTicketIds = [110u] }
        };
        Check.False((await coordinator.AdmitEndgamePartyAsync(leader, crossedWeek, fixture.Token)).Accepted);
        await Verify(0);
        var success = await coordinator.AdmitEndgamePartyAsync(leader, admission, fixture.Token);
        Check.True(success.Accepted, success.Reason ?? success.Status);
        await Verify(1);
        Check.False((await coordinator.AdmitEndgamePartyAsync(leader, admission, fixture.Token)).Accepted);
        await Verify(1);
        // Only the last member exhausted the shared quota in the other dungeon.
        var last = players[^1];
        await ((IClient110AdvancedDungeonStore)fixture.Store).MutateWeeklyAsync(last.Account.Account,
            state => Client110AdvancedDungeonWeeklyRules.RecordEntry(state, week, last.Identity.Character,
                Client110AdvancedDungeonWeeklyRules.WhiteCloudValleyDungeonId), fixture.Token);
        var fresh = admission with { Cost = admission.Cost with { DeliveryKey = "adv:test:" + Guid.NewGuid().ToString("N") } };
        Check.False((await coordinator.AdmitEndgamePartyAsync(leader, fresh, fixture.Token)).Accepted);
        await Verify(1, lastAtLimit: true);
    }
}

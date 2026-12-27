using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110LegionPreBakalTests
{
    private sealed class PendingTemplates : ILocalItemTemplates
    {
        public LocalItemTemplate Get(uint template) => new(template, LocalItemKind.Stackable,
            121, 176, ushort.MaxValue, 1000, 0, 1, ushort.MaxValue, SampleHash);
    }

    private sealed class PendingProbe : IClient110PendingMailStore
    {
        public List<Client110PendingMail> Rows { get; } = [];
        public bool Fail { get; set; } = true;
        public bool LoseReply { get; set; }
        public int Attempts { get; private set; }
        public Task AppendPendingMailAsync(IEnumerable<Client110PendingMail> rows, CancellationToken token)
        {
            Attempts++;
            if (Fail) throw new IOException("Synthetic batch failure before commit");
            foreach (var row in rows)
            {
                if (Rows.SingleOrDefault(saved => saved.DeliveryKey == row.DeliveryKey) is { } previous)
                    Check.Equal(previous.Fingerprint(), row.Fingerprint());
                else
                    Rows.Add(row);
            }
            if (LoseReply) throw new IOException("Synthetic lost COMMIT response");
            return Task.CompletedTask;
        }

        public Task<ImmutableArray<Client110PendingMail>> ReadPendingMailAsync(string account, ushort characterId, CancellationToken token)
            => Task.FromResult(Rows.Where(row => row.Account == account && row.CharacterId == characterId).ToImmutableArray());

        public ValueTask<IPreparedLocalAssetsWrite> PreparePendingMailAsync(LocalAccountSnapshot account, LocalAssetsSnapshot before,
            LocalCharacter character, LocalAssetsSnapshot next, LocalCommerceCommand command, LocalChannelTownScene? scene, CancellationToken token)
            => throw new InvalidOperationException("A dungeon must not deliver pending rewards");
    }

    private static async Task LegionQuestMaterials(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var catalog = Client110LegionBakalCatalog.Load(provider);
        var start = new DateTimeOffset(2023, 3, 16, 6, 0, 0, TimeSpan.FromHours(8));
        short[][] expected = [[3,2,1,-1], [4,3,2,-1], [0,4,3,-1], [1,0,4,-1], [2,1,0,-1]];
        for (int week = 0; week <= 5; week++)
        {
            var boundary = start.AddDays(week * 7);
            var table = catalog.DimensionCloister;
            Check.True(table.BossOrderForWeek(Client110LegionEntries.CurrentWeek(boundary)).SequenceEqual(expected[week % 5]));
            Check.True(table.BossOrderForWeek(Client110LegionEntries.CurrentWeek(boundary.AddTicks(-1))).SequenceEqual(expected[(week + 4) % 5]));
        }

        var store = new PendingProbe { Fail = false, LoseReply = true };
        async ValueTask<RouteResult> Complete(WirePacket packet, RouteContext context)
        {
            if (packet.Opcode == 117)
            {
                var run = context.Session.Snapshot.Get<LocalDungeonState>()!;
                await context.Session.SubmitAsync(new SeedStateCommand(run with
                    { Phase = LocalDungeonPhase.Ready, DungeonCleared = true, ClearElapsedMilliseconds = 45000 }));
            }
            return new("Cleared");
        }
        await using var h = await CreateHarnessAsync(84, 160, catalog, false, innerFallback: Complete, clock: () => start,
            pending: store, templates: new PendingTemplates(), quests: quests);
        var empty = h.Session.Snapshot.Get<LocalAccountSnapshot>()!;
        var hero = empty.Selected!;
        var assets = new LocalAssetsSnapshot(empty.OwnerGuid, empty.Epoch, hero.Id, 1, []);
        LocalAccountSnapshot WithQuest(ushort id, bool stale = false)
        {
            var active = new LocalActiveQuest(stale ? "old" : quests.Get(id)!.Hash, [1], ImmutableHashSet<string>.Empty);
            var state = hero.Gameplay.Quests with { Active = hero.Gameplay.Quests.Active.Add(id, active) };
            var actor = hero with { Gameplay = hero.Gameplay with { Quests = state } };
            return empty with { Selected = actor, Characters = [actor] };
        }
        uint Item(LocalAccountSnapshot owner, uint map, bool qualified = true, LocalAssetsSnapshot? held = null)
            => Client110LegionPreBakalModule.QuestMaterial(quests, owner, held ?? assets, map, qualified);

        var cloister = WithQuest(21099);
        for (int i = 0; i < 5; i++)
        {
            uint map = catalog.DimensionCloister.Bosses[i].DungeonId;
            Check.Equal(10338758u + (uint)i, Item(cloister, map));
            Check.Equal(0u, Item(empty, map));
            Check.Equal(0u, Item(cloister, map, false));
            Check.Equal(0u, Item(WithQuest(21099, true), map));
        }
        var dusky = WithQuest(22481);
        Check.Equal(0u, Item(cloister, 100003433));
        Check.Equal(0u, Item(dusky, 100003431));
        Check.Equal(0u, Item(dusky, 100003432));
        Check.Equal(0u, Item(dusky, 100003433, false));
        Check.Equal(10350713u, Item(dusky, 100003433));
        Check.Equal(0u, Item(dusky, 100003433, held: assets with { CharacterId = 1002 }));
        var material = new PendingTemplates().Get(10350713);
        LocalAssetsSnapshot Holding(uint count) => LocalAssetMutations.PlanGrant(dusky, assets, new LocalAssetGrant(material, count, new(0, 0)));
        Check.Equal(10350713u, Item(dusky, 100003433, held: Holding(4)));
        Check.Equal(0u, Item(dusky, 100003433, held: Holding(5)));
        Check.Equal(0u, LocalQuestsRules.Remaining(dusky.Selected!, Holding(5), quests.Get(22481)!, quests));

        await h.Session.SubmitAsync(new SeedStateCommand(cloister, assets));
        await h.SendAsync(2042, BuildC2042(102u), 1);
        await h.SendAsync(2079, BuildC2046OrC2079(action: 1u, operIndex: 9), 2);
        await h.SendAsync(2079, BuildC2046OrC2079(action: 2u, operIndex: 9), 3);
        await h.SendAsync(2044, BuildC2044(102u, 0), 4);
        Check.Equal(100003195u, h.Session.Snapshot.Get<LocalDungeonState>()!.Definition!.Id);
        await Check.ThrowsAsync<IOException>(() => h.SendAsync(117, [0, 0], 5));
        var first = store.Rows.Single();
        Check.Equal(1u, first.Draft.Attachments.Single(x => x.Template.TemplateId == 10338761u).Count);
        store.LoseReply = false;
        await h.SendAsync(70, [], 6);
        await h.SendAsync(70, [], 7);
        Check.Equal(first.Fingerprint(), store.Rows.Single().Fingerprint());
    }

    private static async Task PendingRewardReentry(bool delayedTemplates)
    {
        var catalog = Client110LegionBakalCatalog.Default;
        uint dungeon = catalog.Ispins.Dragons[0].DungeonId;
        var now = new DateTimeOffset(2026, 12, 30, 21, 59, 59, TimeSpan.Zero);
        var store = new PendingProbe();
        var templates = new RecoveringTemplates { Available = !delayedTemplates };
        Guid id = Guid.NewGuid();
        await using var h = await CreateHarnessAsync(81, catalog.Ispins.TownId, catalog, false,
            innerFallback: async (packet, ctx) =>
            {
                if (packet.Opcode == 39)
                {
                    var room = new LocalDungeonRoom(0, 0, dungeon, []);
                    var def = new LocalDungeonDefinition(dungeon, 110, 0, 0, 0, room);
                    await ctx.Session.SubmitAsync(new SeedStateCommand(
                        new LocalDungeonState(ctx.Session.Id, 1, 1001, LocalDungeonPhase.Ready, -81, [dungeon], def, 1)
                        { RunId = id, Room = room, DungeonCleared = true, Client110SpecialLobbyEntry = true }));
                }
                return new("Handled");
            }, clock: () => now, pending: store, templates: templates);
        if (delayedTemplates)
            await Check.ThrowsAsync<InvalidDataException>(() => h.SendAsync(39, new byte[4], 1));
        else
            await Check.ThrowsAsync<IOException>(() => h.SendAsync(39, new byte[4], 1));
        var week = Client110LegionEntries.CurrentWeek(now);
        now = now.AddSeconds(1);
        store.Fail = false;
        await using var next = new GameSession(64, new SeedExecutor());
        await h.ReenterTownAsync(next);
        if (delayedTemplates)
        {
            Check.Equal(0, store.Attempts);
            Check.Equal(LocalEntryPhase.TownReady, next.Snapshot.Get<LocalAccountSnapshot>()!.Phase);
            templates.Available = true;
            await h.ReenterTownAsync(next);
        }
        Check.Equal(1, store.Rows.Count);
        Check.True(store.Rows.Single().DeliveryKey.StartsWith($"ispins:{week}:0:{id:N}:", StringComparison.Ordinal));
        await h.ReenterTownAsync(next);
        Check.Equal(delayedTemplates ? 1 : 2, store.Attempts);
    }

    private sealed class RecoveringTemplates : ILocalItemTemplates
    {
        private readonly PendingTemplates templates = new();
        public bool Available { get; set; }
        public LocalItemTemplate? Get(uint template) => Available ? templates.Get(template) : null;
    }

    private static (int Channel, ushort Town, uint Dungeon)[] ManagedBattles(Client110LegionBakalCatalog catalog) =>
        [
            (81, catalog.Ispins.TownId, catalog.Ispins.Dragons[0].DungeonId),
            (84, catalog.DimensionCloister.TownId, catalog.DimensionCloister.Bosses[0].DungeonId),
            (91, catalog.DuskyIsland.TownId, catalog.DuskyIsland.Bosses[0].DungeonId),
            (83, 161, catalog.PreBakal.DungeonId)
        ];

    private static async Task CombatDelivery(ushort opcode, bool disconnect = false, bool failWrite = false)
    {
        var catalog = Client110LegionBakalCatalog.Default;
        const ushort actor = 1;
        ushort combat = opcode == 39 ? (ushort)38 : (ushort)115;
        byte[] body = opcode == 39
            ? new PacketWriter(70).U32(actor).U16(1001).Raw(new byte[64]).Bytes()
            : new PacketWriter(39).U16(1001).U16(actor).Raw(new byte[35]).Bytes();
        foreach (var (channel, town, dungeon) in ManagedBattles(catalog))
        {
            var store = new PendingProbe { Fail = failWrite };
            var sent = new List<(ushort Opcode, int Saved)>();
            bool finishing = false;
            void Observe(WirePacket frame)
            {
                sent.Add((frame.Opcode, store.Rows.Count));
                if (finishing && disconnect && frame.Opcode == combat)
                    throw new IOException("Combat socket closed on first clear notice");
            }

            async ValueTask<RouteResult> Inner(WirePacket packet, RouteContext ctx)
            {
                if (packet.Opcode != opcode) return new("Handled");
                var run = ctx.Session.Snapshot.Get<LocalDungeonState>()!;
                if (finishing)
                    await ctx.Session.SubmitAsync(new SeedStateCommand(run with
                    {
                        DungeonCleared = true, DeadActors = run.DeadActors.Add(actor), ClearElapsedMilliseconds = 10000
                    }));
                byte[] notice = opcode == 39 ? Client110DungeonPackets.DropsN38(actor)
                    : finishing ? LocalDungeonSettlementPackets.BossConfirmed(actor) : LocalDungeonSettlementPackets.ObjectConfirmed(actor);
                await ctx.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0, combat, packet.Sequence, notice), default);
                if (finishing)
                    await ctx.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0, 31, packet.Sequence,
                        Client110DungeonPackets.DungeonClearedNoticeN31()), default);
                return new("LocalDungeonCombatAccepted");
            }

            await using var h = await CreateHarnessAsync(channel, town, catalog, false, innerFallback: Inner,
                clock: () => new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero),
                pending: store, templates: new PendingTemplates(), observeSend: Observe);
            var room = new LocalDungeonRoom(0, 0, dungeon, []);
            var definition = new LocalDungeonDefinition(dungeon, 110, 0, 0, 0, room);
            var runId = Guid.NewGuid();
            await h.Session.SubmitAsync(new SeedStateCommand(
                new LocalDungeonState(h.Session.Id, 1, 1001, LocalDungeonPhase.Ready, -channel, [dungeon], definition, 1)
                { Room = room, RunId = runId, Client110SpecialLobbyEntry = true }));
            await h.SendAsync(opcode, body, 1);
            Check.Equal(0, store.Attempts);
            Check.Equal(combat, sent.First().Opcode);
            sent.Clear();
            finishing = true;
            if (failWrite)
            {
                // A second C39 now takes the already-dead branch, bypassing Inner.
                for (ushort seq = 2; seq <= 3; seq++)
                {
                    await Check.ThrowsAsync<IOException>(() => h.SendAsync(opcode, body, seq));
                    Check.Equal(0, sent.Count);
                    Check.Equal(0, store.Rows.Count);
                }
                store.Fail = false;
            }
            if (disconnect)
            {
                await Check.ThrowsAsync<IOException>(() => h.SendAsync(opcode, body, 4));
                Check.Equal(combat, sent.Single().Opcode);
            }
            else
            {
                await h.SendAsync(opcode, body, 4);
                Check.Equal(combat, sent.First().Opcode);
                if (!failWrite || opcode != 39) Check.Equal((ushort)31, sent[1].Opcode);
                Check.True(sent.Any(frame => frame.Opcode == (channel == 83 ? 2292 : 2260)));
            }
            Check.True(sent.All(frame => frame.Saved == 1));
            var saved = store.Rows.Single();
            Check.True(saved.DeliveryKey.Contains(runId.ToString("N"), StringComparison.Ordinal));
            int attempts = store.Attempts;
            await h.SendAsync(70, [], 5);
            await using var next = new GameSession(64, new SeedExecutor());
            await h.ReenterTownAsync(next);
            Check.Equal(attempts, store.Attempts);
            Check.Equal(saved.Fingerprint(), store.Rows.Single().Fingerprint());
        }
    }

    private static async Task PendingRewardExit(ushort action, bool interruptedClear = false, bool delayedTemplates = false)
    {
        var catalog = Client110LegionBakalCatalog.Default;
        foreach (var (channel, town, dungeon) in ManagedBattles(catalog))
        {
            var now = new DateTimeOffset(2026, 12, 30, 21, 59, 59, TimeSpan.Zero);
            var store = new PendingProbe();
            long originalWeek = Client110LegionEntries.CurrentWeek(now);
            var templates = new RecoveringTemplates { Available = !interruptedClear };
            var runId = Guid.NewGuid();
            int returns = 0;
            async ValueTask<RouteResult> Inner(WirePacket packet, RouteContext ctx)
            {
                if (packet.Opcode == 39)
                {
                    var room = new LocalDungeonRoom(0, 0, dungeon, []);
                    var def = new LocalDungeonDefinition(dungeon, 110, 0, 0, 0, room);
                    await ctx.Session.SubmitAsync(new SeedStateCommand(
                        new LocalDungeonState(ctx.Session.Id, 1, 1001, LocalDungeonPhase.Ready, -channel, [dungeon], def, 1)
                        { RunId = runId, Room = room, DungeonCleared = true, Client110SpecialLobbyEntry = true }));
                    if (interruptedClear) throw new IOException("Combat reply lost after committing the clear");
                }
                else if (packet.Opcode == 42 || packet.Opcode == 72 && packet.Body[0] == 1)
                {
                    Check.Equal(1, store.Rows.Count);
                    returns++;
                    var run = ctx.Session.Snapshot.Get<LocalDungeonState>()!;
                    await ctx.Session.SubmitAsync(new SeedStateCommand(run with { Phase = LocalDungeonPhase.Idle }));
                }
                return new("Handled");
            }
            await using var h = await CreateHarnessAsync(channel, (ushort)town, catalog, false,
                innerFallback: Inner, clock: () => now, pending: store, templates: templates);
            byte[] body = action == 42 ? [] : [1, 2, 0];
            await Check.ThrowsAsync<IOException>(() => h.SendAsync(39, new byte[4], 1));
            await h.SendAsync(72, [2, 2, 0], 2);
            Check.Equal(0, store.Rows.Count);
            if (interruptedClear)
            {
                await Check.ThrowsAsync<InvalidDataException>(() => h.SendAsync(action, body, 3));
                Check.Equal(0, store.Attempts);
                Check.Equal(0, returns);
                Check.Equal(LocalDungeonPhase.Ready, h.Session.Snapshot.Get<LocalDungeonState>()!.Phase);
                if (delayedTemplates) now = now.AddSeconds(1);
                templates.Available = true;
            }
            await Check.ThrowsAsync<IOException>(() => h.SendAsync(action, body, 3));
            Check.Equal(0, returns);
            Check.Equal(runId, h.Session.Snapshot.Get<LocalDungeonState>()!.RunId);

            store.Fail = false;
            store.LoseReply = true;
            await Check.ThrowsAsync<IOException>(() => h.SendAsync(action, body, 4));
            var original = store.Rows.Single();
            Check.True(original.DeliveryKey.Contains(runId.ToString("N"), StringComparison.Ordinal));
            Check.Equal(0, returns);
            Check.Equal(originalWeek.ToString(), original.DeliveryKey.Split(':')[1]);
            if (action == 42 && !delayedTemplates) now = now.AddSeconds(1);
            store.LoseReply = false;
            await h.SendAsync(action, body, 5);
            Check.Equal(1, returns);
            Check.Equal(LocalDungeonPhase.Idle, h.Session.Snapshot.Get<LocalDungeonState>()!.Phase);
            Check.Equal(original.Fingerprint(), store.Rows.Single().Fingerprint());
        }
    }

    private static async Task PendingRewardExitEligibility()
    {
        var catalog = Client110LegionBakalCatalog.Default;
        uint dungeon = catalog.Ispins.Dragons[0].DungeonId;
        var store = new PendingProbe { Fail = false };
        // Keep the run alive after each exit request to exercise a replay before the return commits.
        await using var h = await CreateHarnessAsync(81, catalog.Ispins.TownId, catalog, true,
            innerFallback: (_, _) => ValueTask.FromResult(new RouteResult("Handled")),
            clock: () => new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero),
            pending: store, templates: new PendingTemplates());
        var room = new LocalDungeonRoom(0, 0, dungeon, []);
        var def = new LocalDungeonDefinition(dungeon, 110, 0, 0, 0, room);
        var run = new LocalDungeonState(h.Session.Id, 1, 1001, LocalDungeonPhase.Ready, -81, [dungeon], def, 1)
            { RunId = Guid.NewGuid(), Room = room, DungeonCleared = true, Client110SpecialLobbyEntry = true };
        await h.Session.SubmitAsync(new SeedStateCommand(new LocalAssetsSnapshot(h.Session.Id, 1, 1001, 1, [])));
        foreach (var invalid in new[] { run with { DungeonCleared = false }, run with { Epoch = 2 },
                     run with { CharacterId = 1002 }, run with { Owner = Guid.NewGuid() }, run with { RunId = Guid.Empty } })
        {
            await h.Session.SubmitAsync(new SeedStateCommand(invalid));
            await h.SendAsync(42, [], 1);
        }
        await h.Session.SubmitAsync(new SeedStateCommand(run));
        await h.SendAsync(72, [2, 2, 0], 2);
        await h.SendAsync(72, [1, 2, 0, 0], 3);
        await h.SendAsync(42, [1], 4);
        Check.Equal(0, store.Attempts);
        await h.SendAsync(72, [1, 2], 5);
        Check.True(store.Rows.Single().DeliveryKey.Contains(run.RunId.ToString("N"), StringComparison.Ordinal));
        await h.SendAsync(42, [], 6);
        await h.SendAsync(70, [], 7);
        await h.Session.SubmitAsync(new SeedStateCommand(run with { RunId = Guid.NewGuid() }));
        await h.SendAsync(42, [], 8);
        Check.Equal(1, store.Attempts);
        var sync = await h.SendAsync(4, new byte[4], 9);
        Check.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(sync.Single(p => p.Opcode == 2262).Body.AsSpan(2)));
    }

    private static async Task PendingRewardRoutes()
    {
        var catalog = Client110LegionBakalCatalog.Default;
        var templates = new PendingTemplates();
        var now = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        foreach (var (channel, town, dungeon, key) in new[]
        {
            (81, catalog.Ispins.TownId, catalog.Ispins.Dragons[0].DungeonId, "ispins:"),
            (84, catalog.DimensionCloister.TownId, catalog.DimensionCloister.Bosses[0].DungeonId, "cloister:"),
            (91, catalog.DuskyIsland.TownId, catalog.DuskyIsland.Bosses[0].DungeonId, "dusky:"),
            (83, (ushort)161, catalog.PreBakal.DungeonId, "prebakal:")
        })
        {
            var store = new PendingProbe();
            var runId = Guid.NewGuid();
            async ValueTask<RouteResult> Clear(WirePacket packet, RouteContext ctx)
            {
                if (packet.Opcode == 39)
                {
                    var room = new LocalDungeonRoom(0, 0, dungeon, []);
                    var def = new LocalDungeonDefinition(dungeon, 110, 0, 0, 0, room);
                    await ctx.Session.SubmitAsync(new SeedStateCommand(
                        new LocalDungeonState(ctx.Session.Id, 1, 1001, LocalDungeonPhase.Ready, -channel, [dungeon], def, 1)
                        { RunId = runId, Room = room, DungeonCleared = true, ClearElapsedMilliseconds = 10000, Client110SpecialLobbyEntry = true }));
                }
                return new("Clear");
            }

            await using var harness = await CreateHarnessAsync(channel, (ushort)town, catalog, false,
                innerFallback: Clear, clock: () => now, pending: store, templates: templates);
            await Check.ThrowsAsync<IOException>(() => harness.SendAsync(39, new byte[4], 1));
            Check.Equal(0, store.Rows.Count);
            store.Fail = false;
            var notices = await harness.SendAsync(70, [], 2);
            Check.True(notices.Any(p => p.Opcode == (channel == 83 ? 2292 : 2260)), key);
            Check.False(notices.Any(p => p.Opcode is 14 or 97));
            var saved = store.Rows.Single();
            Check.True(saved.DeliveryKey.StartsWith(key, StringComparison.Ordinal));
            Check.True(saved.DeliveryKey.Contains(runId.ToString("N"), StringComparison.Ordinal));
            Check.True(saved.PreferDirectBag && saved.Draft.Attachments.Length > 0);
            Check.Equal((ushort)1001, saved.CharacterId);
            await harness.SendAsync(70, [], 3);
            Check.Equal(1, store.Rows.Count);

            if (channel != 83) continue;
            async Task<uint> Used(bool strict, bool delivered)
            {
                await using var rebuilt = await CreateHarnessAsync(channel, (ushort)town, catalog, strict,
                    innerFallback: Clear, clock: () => now, pending: store, templates: templates);
                var assets = new LocalAssetsSnapshot(rebuilt.Session.Id, 1, 1001, 1, []);
                if (delivered)
                {
                    string receipt = $"direct-reward:{saved.DeliveryKey}";
                    assets = LocalReceiptChanges.Add(assets, new(receipt, "{}", "{}"));
                }
                await rebuilt.Session.SubmitAsync(new SeedStateCommand(assets));
                var sync = await rebuilt.SendAsync(120, [], 4);
                var counts = sync.Single(p => p.Opcode == 1434);
                return BinaryPrimitives.ReadUInt32LittleEndian(counts.Body.AsSpan(20, 4));
            }

            Check.Equal(1u, await Used(true, false));
            Check.Equal(0u, await Used(false, false));
            store.Rows.Clear();
            Check.Equal(1u, await Used(true, true));
            now = now.AddDays(7);
            Check.Equal(0u, await Used(true, true));
        }
    }

    private static async Task PendingLostCommitReply()
    {
        var catalog = Client110LegionBakalCatalog.Default;
        uint dungeon = catalog.Ispins.Dragons[0].DungeonId;
        foreach (bool crossWeek in new[] { false, true })
        {
            var now = new DateTimeOffset(2026, 12, 30, 21, 59, 59, TimeSpan.Zero);
            var store = new PendingProbe { Fail = false, LoseReply = true };
            Guid runId = Guid.NewGuid();
            await using var harness = await CreateHarnessAsync(81, catalog.Ispins.TownId, catalog, true,
                innerFallback: async (pkt, ctx) =>
                {
                    if (pkt.Opcode == 39)
                    {
                        var room = new LocalDungeonRoom(0, 0, dungeon, []);
                        var def = new LocalDungeonDefinition(dungeon, 110, 0, 0, 0, room);
                        await ctx.Session.SubmitAsync(new SeedStateCommand(
                            new LocalDungeonState(ctx.Session.Id, 1, 1001, LocalDungeonPhase.Ready, -81, [dungeon], def, 1)
                            { RunId = runId, Room = room, DungeonCleared = true, Client110SpecialLobbyEntry = true }));
                    }
                    return new("Clear");
                }, clock: () => now, pending: store, templates: new PendingTemplates());

            async Task<ushort> ReadUsed()
            {
                var sync = await harness.SendAsync(4, new byte[4], 1);
                return BinaryPrimitives.ReadUInt16LittleEndian(sync.Single(p => p.Opcode == 2262).Body.AsSpan(2));
            }

            await harness.Session.SubmitAsync(new SeedStateCommand(new LocalAssetsSnapshot(harness.Session.Id, 1, 1001, 1, [])));
            Check.Equal((ushort)0, await ReadUsed());
            await Check.ThrowsAsync<IOException>(() => harness.SendAsync(39, new byte[4], 2));
            var original = store.Rows.Single();
            Check.Equal((ushort)1, await ReadUsed());
            if (crossWeek) now = now.AddSeconds(1);
            store.LoseReply = false;
            await harness.SendAsync(70, [], 3);
            await harness.SendAsync(70, [], 4);
            Check.Equal(original.Fingerprint(), store.Rows.Single().Fingerprint());
            Check.Equal((ushort)(crossWeek ? 0 : 1), await ReadUsed());

            runId = Guid.NewGuid();
            await harness.SendAsync(39, new byte[4], 5);
            Check.Equal(crossWeek ? 2 : 1, store.Rows.Count);
            Check.Equal((ushort)1, await ReadUsed());
        }
    }

    public static IEnumerable<(string, Func<Task>)> PendingMySqlCases()
    {
        yield return ("110CN legion pending MySQL rollback cold delivery direct receipt and replay", PendingRewardMySql);
    }

    private static async Task PendingRewardMySql()
    {
        await using var f = await LocalGmGameTests.NewMySql();
        var templates = new PendingTemplates();
        var owner = f.Account.Account;
        ushort id = f.Account.Selected!.Id;
        var draft = new LocalSystemMailDraft("系统", "作战奖励", "通关奖励", 0,
            [new(templates.Get(10332470), 3, new(0, 0))]);
        var row = new Client110PendingMail(owner, id, $"ispins:1:0:{Guid.NewGuid():N}:{owner}:{id}", draft, PreferDirectBag: true);
        var store = (IClient110PendingMailStore)f.AssetsStore;
        var conflict = row with { Draft = draft with { Gold = 1 } };
        await Check.ThrowsAsync<InvalidDataException>(() => store.AppendPendingMailAsync([row, conflict], default));
        Check.True((await store.ReadPendingMailAsync(owner, id, default)).IsEmpty);
        await store.AppendPendingMailAsync([row], default);
        await store.AppendPendingMailAsync([row], default);

        await f.Database!.Factory.ClearPoolAsync();
        var cold = new MySqlStateStore(f.Lease!);
        var saved = (await cold.ReadPendingMailAsync(owner, id, default)).Single();
        Check.Equal(row.Fingerprint(), saved.Fingerprint());
        Check.True((await cold.ReadPendingMailAsync(owner, (ushort)(id + 1), default)).IsEmpty);
        var command = new LocalSystemMailCommand(saved.DeliveryKey, saved.Draft, 1800000000, PreferDirectBag: true)
        {
            ExpectedScope = new(owner, f.Account.OwnerGuid, f.Account.Epoch, id, 0),
            PendingMail = saved
        };
        var commerce = new LocalCommerceExecutor(cold, new DummyCommerceCatalog(), templates, new FoundationExecutor());
        async Task<LocalCommerceStatus> Deliver()
            => ((LocalCommerceOutcome)f.Apply(await commerce.ExecuteAsync(command, f.Context, default)).Outcome!).Result;

        var before = f.Assets;
        await LocalGmGameTests.ExecuteMySql(f,
            "CREATE TRIGGER fail_legion_reward BEFORE INSERT ON local_item_assets FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='rollback pending reward'");
        try
        {
            Check.Equal(LocalCommerceStatus.PersistenceFailure, await Deliver());
        }
        finally
        {
            await LocalGmGameTests.ExecuteMySql(f, "DROP TRIGGER fail_legion_reward");
        }

        await f.ColdUnchanged(before);
        Check.Equal(1, (await cold.ReadPendingMailAsync(owner, id, default)).Length);
        Check.Equal(LocalCommerceStatus.MailDelivered, await Deliver());
        Check.True((await cold.ReadPendingMailAsync(owner, id, default)).IsEmpty);
        f.Account = await LocalGmGameTests.ColdAccount(f);
        f.Assets = await f.ReadColdAssets(f.Account);
        Check.True(f.Assets.Receipts.ContainsKey($"direct-reward:{row.DeliveryKey}"));
        Check.Equal(3u, f.Assets.Items.Single(item => item.Template.TemplateId == 10332470).Count);
        var delivered = f.Assets;
        await cold.AppendPendingMailAsync([row], default);
        Check.True((await cold.ReadPendingMailAsync(owner, id, default)).IsEmpty);
        Check.Equal(LocalCommerceStatus.MailDelivered, await Deliver());
        await f.ColdUnchanged(delivered);
    }
}

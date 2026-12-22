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
    private sealed class Executor : ICommandExecutor
    {
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => ValueTask.FromResult(new CommandEffect("Load", new Loaded(((Seed)command).States.ToImmutableArray())));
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
            Client110FestivalItemsModule.AddQuests110(frames, actor, assets, quests, true, context: context);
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
                Check.True(!Flags().Intersect(new uint[] { 3779, 4832, 5935, 12384, 12394, 12881, 12950, 13748, 12422 }).Any());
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

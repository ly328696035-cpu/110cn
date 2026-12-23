using System.Buffers.Binary;
using System.Text;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class LocalDungeonSettlementTests
{
    private sealed record CoffinTown(Fixture Fixture, Client110AccelerationRoster Roster) : SessionCommand;

    private sealed class CoffinSession : ICommandExecutor
    {
        public ICommandExecutor Inner { get; set; } = null!;
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token) =>
            command is CoffinTown town
                ? ValueTask.FromResult(new CommandEffect("Town", new LocalSocialOutcome("Ready",
                    [town.Fixture.Account, town.Fixture.Assets, town.Fixture.Run, town.Roster,
                     new LocalChannelState(LocalChannelKind.Town, true) { SelectionGeneration = 1 }])))
                : Inner.ExecuteAsync(command, context, token);
    }

    private static async Task EnterByChat(GameSession session, Fixture f, Client110AccelerationRoster roster)
    {
        await session.SubmitAsync(new CoffinTown(f, roster));
        var frames = new List<WirePacket>();
        var context = new RouteContext(session, (raw, _) =>
        {
            frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { ChannelId = 14, Client110Bridge = true, NativeChannelInformation = true };
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        byte[] body = new PacketWriter().U8(3).U16(ushort.MaxValue).U32(0)
            .Block(Encoding.GetEncoding(54936).GetBytes("#进入记忆之棺")).Bytes();
        var packet = PacketCodec.Decode(PacketCodec.EncodeGame(PacketDirection.ClientToServer, LocalEntryPackets.RequestClass,
            Client110SocialPackets.ChatOpcode, 7, body), TransportKind.Game, PacketDirection.ClientToServer);
        var registry = new RouteRegistry(Client110SocialModule.Routes([]));
        Check.True(registry.TryGet(packet.Key, out var handler));
        Check.Equal("Client110MemoryCoffinEntered", (await handler.HandleAsync(packet, context, default)).Outcome);
        Check.Equal(Client110SocialPackets.ChatOpcode, frames[0].Opcode);
        Check.True(frames.All(frame => frame.Opcode is not (12 or 15 or 16)));
        Check.True(frames.Where(frame => frame.Opcode is 27 or 28 or 29).Select(frame => frame.Opcode)
            .SequenceEqual(new ushort[] { 27, 28, 29 }));
        f.Account = session.Snapshot.Get<LocalAccountSnapshot>()!;
        f.Assets = session.Snapshot.Get<LocalAssetsSnapshot>()!;
        f.Run = session.Snapshot.Get<LocalDungeonState>()!;
        f.ActorSpace = session.Snapshot.Get<LocalDungeonActorSpace>();
    }

    private static async Task CheckMemorySelector(GameSession session, Fixture f, Client110AccelerationRoster roster,
        ILocalQuestCatalog quests, bool designated)
    {
        const uint id = 100003275;
        await session.SubmitAsync(new CoffinTown(f, designated ? roster : roster with { CharacterIds = [] }));
        var frames = new List<WirePacket>();
        var context = new RouteContext(session, (raw, _) =>
        {
            frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { ChannelId = 14, Client110Bridge = true, NativeChannelInformation = true };
        var registry = new RouteRegistry(Client110DungeonModule.Routes([], quests));
        async Task Select(uint target)
        {
            var request = PacketCodec.EncodeGame(PacketDirection.ClientToServer, LocalEntryPackets.RequestClass, 15, 1,
                new PacketWriter().U32(target).Bytes());
            var packet = PacketCodec.Decode(request, TransportKind.Game, PacketDirection.ClientToServer);
            Check.True(registry.TryGet(packet.Key, out var handler));
            await handler.HandleAsync(packet, context, default);
        }
        await Select(0);
        byte[] permissions = frames.Single(p => p.Opcode == 5).Body;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(permissions);
        Check.Equal(2 + count * 5, permissions.Length);
        Check.Equal(designated ? 1 : 0, Enumerable.Range(0, count)
            .Count(i => BinaryPrimitives.ReadUInt32LittleEndian(permissions.AsSpan(2 + 5 * i)) == id));
        Check.Equal(1, frames.Count(p => p.Opcode == 27));
        Check.True(frames.Any(p => p.Opcode == 1722) && frames.Any(p => p.Opcode == 1772));
        Check.Equal((ushort)114, session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Progression.Fatigue);
        if (!designated)
        {
            Check.True(!frames.Any(p => p.Opcode == 2));
            return;
        }
        Check.True(frames.Any(p => p.Opcode == 2), "Missing actor refresh for the single memory coffin slot");
        byte[] actor = frames.Single(p => p.Opcode == 2).Body;
        Check.Equal((byte)0, actor[0]);
        Check.Equal(110, BinaryPrimitives.ReadInt32LittleEndian(actor.AsSpan(5 + 0x51)));
        Check.Equal((byte)0, actor[5 + 0x21]);
        Check.Equal(f.Account.Selected!.Id, BinaryPrimitives.ReadUInt16LittleEndian(actor.AsSpan(201)));
        int job = 207 + BinaryPrimitives.ReadInt32LittleEndian(actor.AsSpan(203));
        Check.Equal((byte)0x24, actor[job + 1]);
        Check.Equal((byte)99, actor[job + 2]);
        Check.True(frames.FindIndex(p => p.Opcode == 2) < frames.FindIndex(p => p.Opcode == 27));
        frames.Clear();
        await Select(id);
        Check.True(frames.Select(p => p.Opcode).SequenceEqual(new ushort[] { 15 }));
    }

    private static async Task MemoryCoffin(string pvf, string profile)
    {
        const uint id = 100003275;
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var towns = new LocalTownRoutes(provider) { RelaxedClient110QuestGates = true };
        towns.Prepare();
        var quests = new LocalQuestCatalog(provider);
        quests.Prepare();
        var skills = new LocalSkillCatalog(provider);
        skills.Prepare([0]);
        var progression = new LocalProgressionCatalog(provider);
        progression.Prepare([0]);
        var catalog = new LocalDungeonCatalog(provider, quests);
        var definition = catalog.PreparedDefinitions().Single(d => d.Id == id);
        Check.Equal(100, towns.DungeonGate(38, 5)!.Value);
        var bootstrap = new CoffinSession();
        await using var session = new GameSession(8, bootstrap);
        await using var f = await Seed("memory-coffin", owner: session.Id);
        var original = f.Account.Selected!;
        var updated = original with { Level = 99, Gameplay = original.Gameplay with
        {
            Progression = original.Gameplay.Progression with { GrowType = 0x24, Fatigue = 114,
                FatigueDay = LocalProgressionRules.DayKey(DateTimeOffset.UtcNow),
                Experience = (ulong)progression.ThresholdForNext(98) }
        } };
        using (var write = await f.Store.PrepareGameplayChangeAsync(f.Account, f.Assets, updated, f.Assets, default))
        { write.Commit(); f.Account = write.ProposedAccount; f.Assets = write.ProposedAssets; }
        var current = f.Account.Selected!;
        var gate = current with { Town = 38, Area = 5, X = 20, Y = 271, Revision = current.Revision + 1 };
        using (var write = await f.Store.PrepareSaveAsync(f.Account, f.Account with { Selected = gate, Characters = [gate] }, false, default))
        { write.Commit(); f.Account = write.Proposed; }
        f.Assets = await f.Store.ReadAssetsAsync(f.Account, default);
        f.Run = LocalDungeonState.Empty;
        var roster = new Client110AccelerationRoster(f.Account.Account, f.Account.OwnerGuid, f.Account.Epoch, [gate.Id]);
        var owner = new LocalDungeonSettlementExecutor(f.Store, f.Store, new LocalRevivalExecutor(f.Store,
            new LocalDungeonExecutor(f.Store, towns, catalog, new FoundationExecutor(), f.Store, quests,
                clientDelegatedCombat: true)), progression: progression, skills: skills);
        var combat = new LocalDungeonCombatExecutor(f.Store, f.Quests, progression, new Exp(), new FoundationExecutor(), true);
        async Task Defeat(ushort actor, bool allowed = true)
        {
            var effect = await combat.ExecuteAsync(Death(actor, gate.Id), f.Context, default);
            Check.True((effect.Prepared is not null) == allowed, ((LocalDungeonCombatOutcome?)effect.Outcome)?.Reason ?? "Unexpected combat outcome");
            if (allowed) f.Apply(effect);
            else Check.True(effect.Outcome is LocalDungeonCombatOutcome { Result: LocalDungeonCombatStatus.Rejected });
        }
        async Task Send(SessionCommand command, object expected, bool designated = true)
        {
            var context = f.Context;
            if (designated)
                context = context with { Snapshot = context.Snapshot with
                    { Modules = context.Snapshot.Modules!.Add(typeof(Client110AccelerationRoster), roster) } };
            var result = f.Apply(await owner.ExecuteAsync(command, context, default)).Outcome;
            var detail = result switch
            {
                LocalDungeonOutcome d => (Status: (object)d.Result, d.Reason),
                LocalDungeonSettlementOutcome s => (Status: (object)s.Result, s.Reason),
                _ => throw new InvalidDataException(command.GetType().Name)
            };
            Check.True(expected.Equals(detail.Status), $"{command.GetType().Name} expected {expected}, got {detail.Status} {detail.Reason}");
        }
        var shortcut = LocalDungeonEnterCommand.MemoryCoffin(gate.Id, f.Account.Epoch);
        await Send(shortcut, LocalDungeonStatus.Rejected, false);
        await Send(LocalDungeonEnterCommand.MemoryCoffin(gate.Id, f.Account.Epoch + 1), LocalDungeonStatus.Rejected);
        await Send(new LocalDungeonSelectCommand(0) { Client110Native = true }, LocalDungeonStatus.SelectorOpened);
        Check.True(f.Run.Permissions.Contains(id));
        await Send(shortcut, LocalDungeonStatus.Rejected);
        await Send(new LocalDungeonSelectCommand(id) { Client110Native = true }, LocalDungeonStatus.SelectorAcknowledged);
        var enter = new LocalDungeonEnterCommand(id, true, 0) { Difficulty = 2 };
        await Send(enter, LocalDungeonStatus.Rejected, false);
        f.Run = LocalDungeonState.Empty;
        bootstrap.Inner = owner;
        await CheckMemorySelector(session, f, roster, quests, false);
        await CheckMemorySelector(session, f, roster, quests, true);
        await EnterByChat(session, f, roster);
        await Send(shortcut, LocalDungeonStatus.Rejected);
        await Send(enter, LocalDungeonStatus.EntryReplay);
        Check.Equal((ushort)112, f.Account.Selected!.Gameplay.Progression.Fatigue);
        await Send(new LocalDungeonLoadedCommand(), LocalDungeonStatus.Loaded);
        Check.Equal(100008312u, f.Run.Scene!.MapId);
        await Send(new LocalDungeonMoveCommand(1, 0), LocalDungeonStatus.RoomStarted);
        await Send(new LocalDungeonLoadedCommand(), LocalDungeonStatus.Loaded);
        Check.Equal(100008313u, f.Run.Scene!.MapId);
        ushort first = LocalDungeonNavigation.SceneActorBase(f.Run);
        var layer = new LocalDungeonMoveCommand(1, 0) { Layer = true, Sequence = 20 };
        await Send(layer, LocalDungeonStatus.Rejected);
        await Defeat(first, false);
        for (int n = 1; n <= 3; n++) await Defeat(checked((ushort)(first + n)));
        await Defeat(first, false);
        Check.True(!f.Run.DungeonCleared);
        await Send(layer, LocalDungeonStatus.RoomStarted);
        await Send(new LocalDungeonLoadedCommand(), LocalDungeonStatus.Loaded);
        Check.Equal(100008314u, f.Run.Scene!.MapId);
        Check.Equal(first, LocalDungeonNavigation.SceneActorBase(f.Run));
        await Defeat(first);
        Check.True(f.Run.DungeonCleared);
        Check.Equal((byte)99, f.Account.Selected!.Level);
        await Send(Confirmation(first, gate.Id), LocalDungeonSettlementStatus.Entered);
        await Send(Play(), LocalDungeonSettlementStatus.Rejected, false);
        await Sql(f, "CREATE TRIGGER coffin_fail BEFORE UPDATE ON local_entry_characters FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='rollback'");
        await Send(Play(), LocalDungeonSettlementStatus.PersistenceFailure);
        Check.Equal((byte)0x24, f.Account.Selected!.Gameplay.Progression.GrowType);
        Check.Equal((byte)99, f.Account.Selected.Level);
        await Sql(f, "DROP TRIGGER coffin_fail");
        await Send(Play(), LocalDungeonSettlementStatus.Completed);
        await Send(Play(), LocalDungeonSettlementStatus.ResultReplay);
        var store = await f.ColdStoreAsync();
        var saved = (await store.ReadLocalEntryAsync(f.Account.OwnerGuid, f.Account.Epoch, default)).Selected!;
        Check.Equal((byte)100, saved.Level);
        Check.Equal((byte)0x34, saved.Gameplay.Progression.GrowType);
        Check.Equal((ulong)progression.ThresholdForNext(99), saved.Gameplay.Progression.Experience);
        Check.Equal((ushort)112, saved.Gameplay.Progression.Fatigue);
        Check.True(!saved.Gameplay.Quests.Cleared.ContainsKey(6423));
        Check.Equal((byte)3, definition.Client110AccelerationAwakening);
    }
}

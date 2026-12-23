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
        ILocalQuestCatalog quests, bool designated, bool manualEntry = false)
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
        ushort sequence = 0;
        async Task Select(uint target)
        {
            var request = PacketCodec.EncodeGame(PacketDirection.ClientToServer, LocalEntryPackets.RequestClass, 15, ++sequence,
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
            Check.True(!frames.Any(p => p.Opcode is 2 or 1606));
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
        int stageIndex = frames.FindIndex(p => p.Opcode == 1606);
        Check.True(frames.FindIndex(p => p.Opcode == 2) < stageIndex && stageIndex < frames.FindIndex(p => p.Opcode == 27));
        byte[] states = frames.Single(p => p.Opcode == 1606).Body;
        Check.Equal(13, states.Length);
        Check.Bytes([2, 2, 2], states[2..5]);
        Check.Equal((byte)0, states[2 + 6]);
        Check.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(states.AsSpan(9)));
        Check.Bytes([0, 0, 2, 2, 2, 2, 4, 2, 0, 0, 0, 0, 0], Client110DungeonPackets.MemoryCoffinSelectorInfo(0x11));
        Check.True(!frames.Any(p => p.Opcode is 16 or 28 or 29));
        frames.Clear();
        await Select(id);
        Check.True(frames.Select(p => p.Opcode).SequenceEqual(new ushort[] { 15 }));
        Check.Equal((ushort)114, session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Progression.Fatigue);
        // Cancel at the actual red gate, then repeat before the first town position report.
        for (int attempt = 0; attempt < 2; attempt++)
        {
            frames.Clear();
            var cancel = PacketCodec.Decode(PacketCodec.EncodeGame(PacketDirection.ClientToServer,
                LocalEntryPackets.RequestClass, 132, ++sequence, []), TransportKind.Game, PacketDirection.ClientToServer);
            Check.True(registry.TryGet(cancel.Key, out var handler));
            await handler.HandleAsync(cancel, context, default);
            Check.True(frames.Select(p => p.Opcode).SequenceEqual(new ushort[] { 23, 24 }));
            Check.Equal((ushort)164, BinaryPrimitives.ReadUInt16LittleEndian(frames[0].Body.AsSpan(10)));
            Check.Equal((ushort)164, BinaryPrimitives.ReadUInt16LittleEndian(frames[1].Body.AsSpan(12)));
            Check.Equal((ushort)271, BinaryPrimitives.ReadUInt16LittleEndian(frames[0].Body.AsSpan(12)));
            Check.Equal((ushort)271, BinaryPrimitives.ReadUInt16LittleEndian(frames[1].Body.AsSpan(14)));
            Check.True(session.Snapshot.Get<LocalTownRecovery>() is { SelectorOnly: true });
            Check.Equal((ushort)114, session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Progression.Fatigue);
        }
        Check.True((await session.SubmitAsync(new LocalTownRecoveryConfirmedCommand())).Outcome
            is LocalTownRecoveryOutcome { Restored: true });
        if (manualEntry)
        {
            frames.Clear();
            await Select(0);
            await Select(id);
            Check.Equal(1, frames.Count(p => p.Opcode == 1606));
            Check.True(!frames.Any(p => p.Opcode is 16 or 28 or 29));
            Check.Equal((ushort)114, session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Progression.Fatigue);
            frames.Clear();
            var body = new PacketWriter(25).U32(id).U8(2)
                .U16(0).U8(0).U8(0).U16(0).U32(0).U8(0).U32(0).U8(0).U32(0).Bytes();
            var enter = PacketCodec.Decode(PacketCodec.EncodeGame(PacketDirection.ClientToServer,
                LocalEntryPackets.RequestClass, 16, ++sequence, body), TransportKind.Game, PacketDirection.ClientToServer);
            Check.True(registry.TryGet(enter.Key, out var handler));
            Check.Equal("LocalDungeonEntryStarted", (await handler.HandleAsync(enter, context, default)).Outcome);
            Check.True(frames.Where(p => p.Opcode is 16 or 28 or 29).Select(p => p.Opcode)
                .SequenceEqual(new ushort[] { 16, 28, 29 }));
            Check.Equal((ushort)112, session.Snapshot.Get<LocalAccountSnapshot>()!.Selected!.Gameplay.Progression.Fatigue);
        }
        f.Account = session.Snapshot.Get<LocalAccountSnapshot>()!;
        f.Assets = session.Snapshot.Get<LocalAssetsSnapshot>()!;
        f.Run = session.Snapshot.Get<LocalDungeonState>()!;
    }

    private static async Task MemoryCoffin(string pvf, string profile, bool manualEntry = false)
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
        await using var f = await Seed(manualEntry ? "coffin-manual" : "memory-coffin", owner: session.Id);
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
        Check.True(towns.AllowsPosition(gate with { Client110LevelAcceleration = true }, new(38, 5, 164, 271, 5)));
        using (var write = await f.Store.PrepareSaveAsync(f.Account, f.Account with { Selected = gate, Characters = [gate] }, false, default))
        { write.Commit(); f.Account = write.Proposed; }
        f.Assets = await f.Store.ReadAssetsAsync(f.Account, default);
        f.Run = LocalDungeonState.Empty;
        var roster = new Client110AccelerationRoster(f.Account.Account, f.Account.OwnerGuid, f.Account.Epoch, [gate.Id]);
        var owner = new LocalDungeonSettlementExecutor(f.Store, f.Store, new LocalRevivalExecutor(f.Store,
            new LocalDungeonExecutor(f.Store, towns, catalog, new FoundationExecutor(), f.Store, quests,
                clientDelegatedCombat: true)), progression: progression, skills: skills);
        var combat = new LocalDungeonCombatExecutor(f.Store, f.Quests, progression, new Exp(), owner, true);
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
        await CheckMemorySelector(session, f, roster, quests, true, manualEntry);
        if (!manualEntry) await EnterByChat(session, f, roster);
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
        await Send(layer with { X = 0 }, LocalDungeonStatus.Rejected);
        await Defeat(first, false);
        await Defeat(checked((ushort)(first + 1)));
        var committed = f.Run;
        f.Run = f.Run with { DeadActors = f.Run.DeadActors.Add(checked((ushort)(first + 2))) };
        await Send(layer, LocalDungeonStatus.Rejected);
        f.Run = committed;
        if (manualEntry)
        {
            // The movie can request the next layer before the last death projects.
            bootstrap.Inner = combat;
            await session.SubmitAsync(new CoffinTown(f, roster));
            var frames = new List<WirePacket>();
            var context = new RouteContext(session, (raw, _) =>
            {
                frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask) { ChannelId = 14, Client110Bridge = true, NativeChannelInformation = true };
            var registry = new RouteRegistry(Client110DungeonModule.Routes([], quests));
            async Task Route(ushort op, ushort sequence, byte[] body, string expected)
            {
                var packet = PacketCodec.Decode(PacketCodec.EncodeGame(PacketDirection.ClientToServer,
                    LocalEntryPackets.RequestClass, op, sequence, body), TransportKind.Game, PacketDirection.ClientToServer);
                Check.True(registry.TryGet(packet.Key, out var handler));
                Check.Equal(expected, (await handler.HandleAsync(packet, context, default)).Outcome);
                f.Account = session.Snapshot.Get<LocalAccountSnapshot>()!;
                f.Assets = session.Snapshot.Get<LocalAssetsSnapshot>()!;
                f.Run = session.Snapshot.Get<LocalDungeonState>()!;
            }
            var move = new byte[118];
            move[0] = move[10] = 1;
            move[100] = 42;
            await Route(45, 20, move, "LocalDungeonLayerDeferred");
            move[100] = 24;
            await Route(45, 21, move, "LocalDungeonLayerDeferred");
            Check.Equal((ushort)20, f.Run.PendingWisdomLayer!.Sequence);
            await Send(new LocalDungeonDrainWisdomLayerCommand(Guid.NewGuid(), 20), LocalDungeonStatus.LayerSkipped);
            await Send(new LocalDungeonDrainWisdomLayerCommand(f.Run.RunId, 21), LocalDungeonStatus.LayerSkipped);
            await Route(39, 22, Death((uint)first + 3, gate.Id).CompleteBody.ToArray(), "LocalDungeonCombatAccepted");
            Check.True(!frames.Any(p => p.Opcode is 45 or 29) && !f.Run.InCinematicLayer && !f.Run.DungeonCleared);
            await Route(39, 23, Death((uint)first + 2, gate.Id).CompleteBody.ToArray(), "LocalDungeonCombatAccepted");
            Check.Bytes([1], frames.Single(p => p.Opcode == 45).Body);
            Check.Equal((ushort)20, frames.Single(p => p.Opcode == 29).Sequence);
            Check.Equal((byte)42, frames.Single(p => p.Opcode == 29).Body[13]);
            Check.True(f.Run is { Phase: LocalDungeonPhase.Loading, InCinematicLayer: true,
                PendingWisdomLayer: null, DungeonCleared: false });
            // A report during loading is consumed without a write so it cannot interrupt the movie.
            var early = await combat.ExecuteAsync(Death(first, gate.Id), f.Context, default);
            Check.True(early.Prepared is null && early.Outcome is LocalDungeonCombatOutcome
                { Result: LocalDungeonCombatStatus.Accepted, Apply: false, Run.DungeonCleared: false });
            await Route(37, 24, new byte[8], "LocalDungeonLoaded");
            await Send(new LocalDungeonDrainWisdomLayerCommand(f.Run.RunId, 20), LocalDungeonStatus.LayerSkipped);
        }
        else
        {
            await Defeat(checked((ushort)(first + 2)));
            await Defeat(checked((ushort)(first + 3)));
            await Defeat(first, false);
            Check.True(!f.Run.DungeonCleared);
            // A projected run can lag one committed receipt. Reconcile only this room.
            f.Run = f.Run with { DeadActors = f.Run.DeadActors.Remove(checked((ushort)(first + 2))) };
            await Send(layer, LocalDungeonStatus.RoomStarted);
            await Send(new LocalDungeonLoadedCommand(), LocalDungeonStatus.Loaded);
        }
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

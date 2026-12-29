using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class AvatarEmblemTests
{
    private sealed class SocketOwner(QuestCinematicTests.Fixture fixture, ICommandExecutor inner) : ICommandExecutor
    {
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => command is ObserveFrameCommand { Name: "EnterSocketTown" }
                ? ValueTask.FromResult(new CommandEffect("Entered", new LocalSocialOutcome("Ready",
                    [fixture.Account, fixture.Assets, fixture.Replay, new LocalChannelState(LocalChannelKind.Town, Ready: true)])))
                : inner.ExecuteAsync(command, context, token);
    }

    private static async Task<(RouteResult Result, byte[] Ack, long Position)> SendNative(QuestCinematicTests.Fixture f, GameSession session,
        NativeRequestSequence sequence, IFrameHandler handler, ushort op, ushort number, byte[] body)
    {
        var replies = new List<WirePacket>();
        long position = sequence.Observe(number);
        var route = new RouteContext(session, (bytes, _) =>
        {
            replies.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask)
        { Client110Bridge = true, NativeRequestPosition = position, NativeRequestIsNew = sequence.IsNew };
        var result = await handler.HandleAsync(
            new(TransportKind.Game, PacketDirection.ClientToServer, 1, op, number, false, body, []), route, default);
        f.Sync(session);
        var ack = replies.Single(p => p.Class == 1 && p.Opcode == op && p.Sequence == number);
        return (result, ack.Body, position);
    }

    private static async Task NativeSocketOrder(ushort opcode, bool identical = false)
    {
        await using var f = await Create();
        var firstTarget = Slot(f, 700001);
        var device = Slot(f, LocalEquipmentSocketRules.MaterialTemplate);
        var seed = opcode == 908
            ? LocalAssetsRules.PlanGrant(f.Account, f.Assets, new LocalAssetGrant(Equipment(), 1, new(identical ? 1234567u : 1234568u, 45)),
                new LocalAssetGrant(SocketMaterial(), 1, new(1234567u, 0)))
            : LocalAssetsRules.PlanGrant(f.Account, f.Assets, new LocalAssetGrant(Emblem(2520001), 1, new(1234567u, 0)));
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seed, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        var catalog = new Catalog();
        ICommandExecutor executor = new LocalAssetsExecutor(f.AssetsStore, f.Executor());
        executor = new LocalEquipmentSocketExecutor(f.AssetsStore, catalog, executor);
        executor = new LocalEquipmentEmblemExecutor(f.AssetsStore, catalog, executor);
        executor = new LocalEmblemExecutor(f.AssetsStore, catalog, executor);
        await using var session = new GameSession(10, new SocketOwner(f, executor));
        await f.Reconnect(session.Id);
        await session.SubmitAsync(new ObserveFrameCommand("EnterSocketTown"));
        var handlers = Client110FestivalItemsModule.BuildCommandHandlers(Client110FestivalCatalog.Empty, null, () => DateTimeOffset.UtcNow);
        var sequence = new NativeRequestSequence();
        var first = Slot(f, 2520000);
        var second = opcode == 908 ? (ushort)0 : Slot(f, 2520001);
        ushort target = opcode == 201 ? (ushort)0 : firstTarget;
        uint reference = opcode == 201 ? AvatarTemplate().TemplateId : 700001;
        uint Count(uint id) => LocalItemRules.All(f.Assets).SingleOrDefault(i => i.Template.TemplateId == id)?.Count ?? 0;
        LocalItemAsset Carried() => LocalItemRules.All(f.Assets).Single(i => i.Location == 0 && i.Slot == firstTarget);
        int Embedded() => opcode == 201
            ? BinaryPrimitives.ReadInt32LittleEndian(f.Account.Selected!.Gameplay.SpecialAssets.Items.Single().Avatar!.Sockets.AsSpan(2, 4))
            : BinaryPrimitives.ReadInt32LittleEndian(Carried().Raw119.AsSpan(61, 4));

        async Task Send(ushort op, ushort number, bool replace, string expected)
        {
            var writer = new PacketWriter(16);
            if (op == 201) writer.U8(1);
            writer.U16(target).U32(reference);
            if (op == 908) writer.U16(device);
            else writer.U8(1).U16(replace ? second : first).U32(replace ? 2520001u : 2520000u).U8(0).U8(op == 201 ? (byte)0 : (byte)1);
            var (result, ack, position) = await SendNative(f, session, sequence, handlers[op], op, number, writer.Bytes());
            string operation = op == 201 ? "Emblem" : op == 907 ? "EquipmentEmblem" : "EquipmentSocket";
            Check.True(result.Outcome == "Client110" + operation + expected,
                $"C{op} #{position} expected {expected}, got {result.Outcome} {result.Detail}. " +
                $"Socket {Embedded()}, emblems {Count(2520000)}, devices {Count(LocalEquipmentSocketRules.MaterialTemplate)}");
            Check.Equal(expected == "Used" ? (byte)1 : (byte)0, ack[0]);
        }

        if (opcode == 907) await Send(908, 20, false, "Used");
        await Send(opcode, 21, false, "Used");
        var initial = await f.ReadFactsAsync();
        await Send(opcode, 21, false, "Replay");
        Check.Equal(initial, await f.ReadFactsAsync());
        if (opcode == 908)
        {
            var opened = Carried();
            var spare = LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == 700001 && i.InstanceId != opened.InstanceId);
            async Task Move(LocalItemAsset item, ushort slot, ushort seq)
            {
                sequence.Observe(seq);
                var result = await session.SubmitAsync(new LocalAssetsMoveCommand(new(seq, item.Location, item.Slot, item.Template.TemplateId,
                    0, 0, slot, 0, 0, uint.MaxValue, 0, 0)));
                f.Sync(session);
                Check.True(result.Outcome is LocalAssetsOutcome { Result: LocalAssetsStatus.Moved }, "Expected an ordinary bag move");
            }
            await Move(opened, 12, 22);
            await Move(spare, firstTarget, 23);
            Check.Equal(spare.InstanceId, Carried().InstanceId);
            Check.Equal((byte)0, Carried().Raw119[60]);
            var facts = await f.ReadFactsAsync();
            await Send(908, 21, false, "Rejected");
            Check.Equal(facts, await f.ReadFactsAsync());
            Check.Equal(1u, Count(LocalEquipmentSocketRules.MaterialTemplate));
            Check.True(LocalItemRules.Same(spare with { Slot = firstTarget }, Carried()));
            if (identical)
            {
                var plan = LocalEquipmentSocketRules.Plan(f.Account, f.Assets, new(24, firstTarget, 700001, device), catalog, Now);
                var ids = LocalEquipmentSocketRules.SocketedItems(plan);
                Check.True(ids.SetEquals([spare.InstanceId]));
                Check.Throws<InvalidDataException>(() => LocalAssetsRules.ValidateGameplayPlan(
                    f.Account, f.Assets, plan.Character, plan.Assets));
                var rows = LocalItemRules.All(plan.Assets).ToArray();
                var secondGear = rows.Single(i => i.InstanceId == spare.InstanceId);
                var forged = secondGear with { Raw119 = secondGear.Raw119.SetItem(70, 1) };
                var altered = LocalItemRules.WithItems(plan.Assets, rows.Select(i => i.InstanceId == spare.InstanceId ? forged : i));
                Check.Throws<InvalidDataException>(() => LocalAssetsRules.ValidateGameplayPlan(
                    f.Account, f.Assets, plan.Character, altered, socketedItems: ids));
                foreach (var id in new[] { Guid.Empty, opened.InstanceId, Guid.NewGuid() })
                {
                    var copied = LocalItemRules.WithItems(plan.Assets, rows.Append(secondGear with { InstanceId = id, Slot = 13 }));
                    Check.Throws<InvalidDataException>(() => LocalAssetsRules.ValidateGameplayPlan(
                        f.Account, f.Assets, plan.Character, copied, socketedItems: ids));
                }
            }
            await Send(908, 24, false, "Used");
            await f.Reconnect(Guid.NewGuid());
            Check.Equal(0u, Count(LocalEquipmentSocketRules.MaterialTemplate));
            Check.Equal(2, LocalItemRules.All(f.Assets).Count(i => i.Template.TemplateId == 700001 && i.Raw119[60] == 2));
            Check.True(LocalItemRules.All(f.Assets).Where(i => i.Template.TemplateId == 700001)
                .Select(i => i.InstanceId).ToHashSet().SetEquals([spare.InstanceId, opened.InstanceId]));
            return;
        }

        Check.Equal(2520000, Embedded());
        await Send(opcode, 22, true, "Used");
        Check.Equal(2520001, Embedded());
        var after = await f.ReadFactsAsync();
        await Send(opcode, 21, false, "Rejected");
        Check.Equal(after, await f.ReadFactsAsync());
        await Send(opcode, 22, true, "Replay");
        Check.Equal(2520001, Embedded());
        Check.Equal(1u, Count(2520000));
        Check.Equal(0u, Count(2520001));
        // Advancing through an entire counter cycle must permit a new operation with the old wire bytes.
        for (int i = 23; i < 65536 + 21; i++) sequence.Observe(unchecked((ushort)i));
        await Send(opcode, 21, false, "Used");
        await Send(opcode, 21, false, "Replay");
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(2520000, Embedded());
        Check.Equal(0u, Count(2520000));
    }

    private static async Task NativeEmblemCraft(string path, string profile, bool upgrade)
    {
        using var provider = new PvfResourceProvider(path, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var templates = new LocalPvfItemTemplates(provider);
        var sockets = new LocalEmblemSocketCatalog(provider);
        var upgrades = new LocalEmblemUpgradeCatalog(provider, sockets);
        var compound = new LocalEmblemCompoundCatalog(provider, new LocalPlayerMailPolicy(provider, templates));
        const uint emblem = 2500032, ticket = 490706394, device = 2749124, target = 100230670;
        var now = DateTimeOffset.UtcNow;
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Save(f.Account.Selected! with { Level = 110 });
        LocalAssetGrant[] grants;
        if (upgrade)
        {
            var growth = new Client110GrowthCatalog(provider, templates);
            Check.True(upgrades.TryResolve(emblem, emblem, out var next) && next == 490706338);
            grants = [
                LocalGiftBoxRules.Grant(growth.PrepareEquipmentTemplate(target)!, 1, now, 12345),
                LocalGiftBoxRules.Grant(templates.Get(device)!, 1, now),
                LocalGiftBoxRules.Grant(templates.Get(emblem)!, 4, now),
                LocalGiftBoxRules.Grant(templates.Get(ticket)!, 2, now)
            ];
        }
        else
        {
            compound.Prepare([emblem]);
            var input = compound.Source(emblem)!;
            var recipe = compound.Recipe(input.Grade, 2)!;
            Check.Equal(490701286u, recipe.Root);
            Check.True(!recipe.Nodes.TryGetValue(emblem, out var node) || node.Leaf is null);
            grants = [LocalGiftBoxRules.Grant(input.Template, 6, now)];
        }
        var seeded = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], [.. grants], new());
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        ICommandExecutor executor = new LocalEquipmentSocketExecutor(f.AssetsStore, sockets, f.Executor());
        executor = new LocalEquipmentEmblemExecutor(f.AssetsStore, sockets, executor);
        executor = new LocalEmblemCompoundExecutor(f.AssetsStore, compound, executor);
        executor = new LocalEmblemUpgradeExecutor(f.AssetsStore, upgrades, executor);
        await using var session = new GameSession(12, new SocketOwner(f, executor));
        await f.Reconnect(session.Id);
        await session.SubmitAsync(new ObserveFrameCommand("EnterSocketTown"));
        var craft = Client110ConsumablesModule.BuildCommandHandlers(prepareEmblemCompound: compound.Prepare);
        var gear = Client110FestivalItemsModule.BuildCommandHandlers(Client110FestivalCatalog.Empty, null, () => now);
        var sequence = new NativeRequestSequence();
        ushort Slot(uint id) => LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == id).Slot;
        uint Count(uint id) => LocalItemRules.All(f.Assets).SingleOrDefault(i => i.Template.TemplateId == id)?.Count ?? 0;
        int Embedded() => BinaryPrimitives.ReadInt32LittleEndian(
            LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == target).Raw119.AsSpan(61, 4));
        async Task Send(ushort op, ushort number, byte[] body, string expected)
        {
            var handler = op is 256 or 1788 ? craft[op] : gear[op];
            var (result, ack, position) = await SendNative(f, session, sequence, handler, op, number, body);
            Check.True(result.Outcome == "Client110" + expected,
                $"C{op} #{position} expected {expected}, got {result.Outcome} {result.Detail}. Emblems {Count(emblem)}, tickets {Count(ticket)}");
            Check.Equal(expected.EndsWith("Used", StringComparison.Ordinal) ? (byte)1 : (byte)0, ack[0]);
        }
        var slot = Slot(emblem);
        if (upgrade)
        {
            var item = Slot(target);
            var drill = new PacketWriter(8).U16(item).U32(target).U16(Slot(device)).Bytes();
            var embed = new PacketWriter(15).U16(item).U32(target).U8(1).U16(slot).U32(emblem).U8(0).U8(1).Bytes();
            var use = new PacketWriter(29).Raw(new byte[13]).I32(item).I32(0).I32(slot).I32(Slot(ticket)).Bytes();
            await Send(908, 20, drill, "EquipmentSocketUsed");
            await Send(907, 21, embed, "EquipmentEmblemUsed");
            await Send(1788, 22, use, "EmblemUpgradeUsed");
            Check.Equal(490706338, Embedded());
            await Send(907, 23, embed, "EquipmentEmblemUsed");
            Check.Equal((int)emblem, Embedded());
            var after = await f.ReadFactsAsync();
            await Send(1788, 22, use, "EmblemUpgradeRejected");
            Check.Equal(after, await f.ReadFactsAsync());
            Check.Equal(1u, Count(ticket));
            Check.Equal(1u, Count(emblem));
            await Send(1788, 24, use, "EmblemUpgradeUsed");
            await f.Reconnect(Guid.NewGuid());
            Check.Equal(490706338, Embedded());
            Check.Equal(0u, Count(ticket));
            Check.Equal(0u, Count(emblem));
        }
        else
        {
            var combine = new PacketWriter(13).U8(2).U32(emblem).U16(slot).U32(emblem).U16(slot).Bytes();
            await Send(256, 20, combine, "EmblemCompoundUsed");
            await Send(256, 20, combine, "EmblemCompoundReplay");
            await Send(256, 21, combine, "EmblemCompoundUsed");
            var after = await f.ReadFactsAsync();
            Check.Equal(2u, Count(emblem));
            await Send(256, 20, combine, "EmblemCompoundRejected");
            Check.Equal(after, await f.ReadFactsAsync());
            await Send(256, 21, combine, "EmblemCompoundReplay");
            for (int i = 1; i <= ushort.MaxValue; i++) sequence.Observe(unchecked((ushort)(21 + i)));
            await Send(256, 21, combine, "EmblemCompoundUsed");
            var committed = f.Assets;
            await f.Reconnect(Guid.NewGuid());
            Check.Equal(0u, Count(emblem));
            foreach (var row in LocalItemRules.All(committed))
                Check.True(LocalItemRules.Same(row, LocalItemRules.All(f.Assets).Single(i => i.InstanceId == row.InstanceId)));
        }
    }
}

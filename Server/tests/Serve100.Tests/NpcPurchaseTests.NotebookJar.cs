using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class NpcPurchaseTests
{
    private sealed class NotebookOwner(QuestCinematicTests.Fixture f, ICommandExecutor inner) : ICommandExecutor
    {
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => command is ObserveFrameCommand { Name: "EnterJarTown" }
                ? ValueTask.FromResult(new CommandEffect("Entered", new LocalSocialOutcome("Ready",
                    [f.Account, f.Assets, f.Replay, new LocalChannelState(LocalChannelKind.Town)])))
                : inner.ExecuteAsync(command, context, token);
    }

    private static async Task NotebookJar(string pvf, string profile, uint notebook, ushort take)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var books = new LocalPvfRandomBoxCatalog(provider);
        Check.Equal(1, books.Prepare([notebook]));
        var book = books.FindRandomBox(notebook)!;
        Check.Equal((ushort)2636, book.UsableEvent);
        uint id = book.Reward.TemplateId;
        var jars = new LocalPvfAncientHeroLuckyBoxCatalog(provider);
        Check.Equal(1, jars.Prepare([id]));
        Check.True(LocalItemRules.SameBoxSourceTemplate(book.Reward, jars.FindLuckyBox(id)!.Source));

        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Position(38, 0, 100, 100);
        await f.Save(f.Account.Selected! with { Level = 110 });
        var now = DateTimeOffset.UtcNow;
        ushort total = checked((ushort)(3 * take));
        var ready = LocalAssetMutations.PlanChange(f.Account, f.Assets, [],
            [LocalGiftBoxRules.Grant(book.Source, total, now), LocalGiftBoxRules.Grant(book.Key, total, now)], new());
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, ready, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        int draws = 0;
        var opener = new LocalAncientHeroLuckyBoxExecutor(f.AssetsStore, jars, new LocalAncientHeroLuckyBoxTests.Towns(),
            f.Executor(), () => now, _ => { draws++; return 0; });
        var chain = new LocalRandomBoxExecutor(f.AssetsStore, books, opener, () => now,
            activities: [.. LocalServerActivities.Current, (ushort)2636]);
        await using var session = new GameSession(12, new NotebookOwner(f, chain));
        await f.Reconnect(session.Id);
        await session.SubmitAsync(new ObserveFrameCommand("EnterJarTown"));
        var routes = LocalAncientHeroLuckyBoxModule.Routes(Client110MallGiftModule.Routes([]));
        var sequence = new NativeRequestSequence();
        uint Count(uint template) => LocalItemRules.All(f.Assets).Where(i => i.Template.TemplateId == template)
            .Aggregate(0u, (n, item) => checked(n + item.Count));
        ushort Slot(uint template) => f.Assets.Items.Single(i => i.Template.TemplateId == template).Slot;
        async Task Send(ushort opcode, ushort seq, byte[] body, string expected)
        {
            var packets = new List<WirePacket>();
            long position = sequence.Observe(seq);
            var route = new RouteContext(session, (raw, _) =>
            {
                packets.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { Client110Bridge = true, NativeRequestPosition = position, NativeRequestIsNew = sequence.IsNew };
            var handler = routes.Single(p => p.Key.Opcode == opcode).Value;
            var frame = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, seq, false, body, []);
            uint before = Count(id);
            var response = await handler.HandleAsync(frame, route, default);
            f.Sync(session);
            Check.True(expected == response.Outcome,
                $"C{opcode} #{position} {id} expected {expected}, got {response.Outcome} {response.Detail}. Jars {before}->{Count(id)} draws {draws}");
            Check.Equal(1, packets.Count(p => p.Class == 1 && p.Opcode == opcode && p.Sequence == seq));
        }
        var toJar = new PacketWriter(15).U8(0).U16(Slot(notebook)).U32(notebook)
            .U16(Slot(book.Key.TemplateId)).U32(book.Key.TemplateId).U16(total).Bytes();
        await Send(1122, 20, toJar, "Client110RandomBoxOpened");
        Check.Equal((uint)total, Count(id));
        Check.Equal(0u, Count(notebook));
        Check.Equal(0u, Count(book.Key.TemplateId));
        var open = new PacketWriter(20).Raw(new byte[13]).U8((byte)(take == 10 ? 1 : 0)).U16(Slot(id)).U32(id).Bytes();
        var oldGauge = f.Assets.TreasureGauge;
        var oldPremium = f.Assets.Premium;
        long oldRevision = f.Assets.Revision;
        Task Open(ushort seq, string result) => Send(2039, seq, open, "LocalAncientHeroLuckyBox" + result);
        await Open(21, "Opened");
        await Open(21, "Replay");
        await Open(22, "Opened");
        Check.Equal(8 * take, draws);
        var facts = await f.ReadFactsAsync();
        await Open(21, "Rejected");
        Check.Equal(facts, await f.ReadFactsAsync());
        await Open(22, "Replay");
        Check.Equal(8 * take, draws);
        Check.Equal((uint)take, Count(id));
        for (int i = 1; i <= ushort.MaxValue; i++) sequence.Observe(unchecked((ushort)(22 + i)));
        await Open(22, "Opened");
        await Open(22, "Replay");
        Check.Equal(oldRevision + 3, f.Assets.Revision);
        Check.Equal(12 * take, draws);
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(0u, Count(id));
        Check.Equal(oldGauge, f.Assets.TreasureGauge);
        Check.Equal(2u * total, Count(490711264));
        Check.True(LocalContractRegistry.TryGet(44, out var contract));
        var expected = LocalContractActivation.Extend(oldPremium, contract, total, now);
        Check.Equal(LocalPremiumRules.Deadline(expected, contract.PremiumType),
            LocalPremiumRules.Deadline(f.Assets.Premium, contract.PremiumType));
        Check.Equal(0u, Count(44));
    }
}

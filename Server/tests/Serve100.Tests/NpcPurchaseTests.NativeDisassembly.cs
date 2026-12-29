using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class NpcPurchaseTests
{
    private static async Task NativeDisassembly()
    {
        var bootstrap = new SaleBootstrap();
        await using var session = new GameSession(8, bootstrap);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        await f.Position(38, 0, 100, 100);
        var catalog = CommerceTests.FixtureCatalog(equipment: true, budgetPolicy: ResourceBudgetPolicy.Client110,
            change: (texts, _) => texts["etc/disjoint.etc"] +=
                "[independent result]\n[particular item]\n[input index]\n20\n[/input index]\n"
                + "[output index]\n10 1000 6\n[/output index]\n[/particular item]\n[/independent result]\n");
        var seeded = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], [], new(Gold: 500));
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        bootstrap.Fixture = f;
        bootstrap.Commerce = new LocalCommerceExecutor(f.AssetsStore, catalog, new CommerceIntegrationTests.Items(), f.Executor());
        await session.SubmitAsync(new ObserveFrameCommand("SeedSale"));
        var sequence = new NativeRequestSequence();
        var buy = Client110QuestsCommerceModule.BuildCommandHandlers(f.Catalog)[21];
        var dismantle = Client110FestivalItemsModule.BuildCommandHandlers(Client110FestivalCatalog.Empty, null,
            () => DateTimeOffset.UtcNow)[26];
        async Task<byte[]> Send(ushort seq, bool purchase, string expected)
        {
            ushort op = purchase ? (ushort)21 : (ushort)26;
            var body = purchase ? new PacketWriter(17).U32(20).U32(1).U32(2).U32(1).U8(0).Bytes()
                : new PacketWriter(10).U8(0).U16(ushort.MaxValue).U32(1).U8(1).U16(9).Bytes();
            var replies = new List<WirePacket>();
            var position = sequence.Observe(seq);
            var route = new RouteContext(session, (bytes, _) =>
            {
                replies.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { NativeRequestPosition = position, NativeRequestIsNew = sequence.IsNew, Client110Bridge = true };
            int held = f.Assets.Weapons.Length;
            var result = await (purchase ? buy : dismantle).HandleAsync(
                new(TransportKind.Game, PacketDirection.ClientToServer, 1, op, seq, false, body, []), route, default);
            f.Sync(session);
            Check.True(result.Outcome == (purchase ? "Client110Commerce" : "Client110Disassemble") + expected,
                $"C{op} #{position} expected {expected}, got {result.Outcome} {result.Detail}. Weapons {held}->{f.Assets.Weapons.Length}");
            return replies.Single(p => p.Opcode == op && p.Class == 1 && p.Sequence == seq).Body;
        }
        await Send(10, true, "Bought");
        var first = LocalItemRules.All(f.Assets).Single(r => r.Location == 0 && r.Slot == 9);
        Check.Equal((ushort)9, first.Slot);
        var receipt = await Send(11, false, "Disassembled");
        Check.Bytes(receipt, await Send(11, false, "Replayed"));
        await Send(12, true, "Bought");
        var next = LocalItemRules.All(f.Assets).Single(r => r.Location == 0 && r.Slot == 9);
        Check.True(next.Slot == first.Slot && next.InstanceId != first.InstanceId);
        string facts = await f.ReadFactsAsync();
        await Send(11, false, "Rejected");
        Check.Equal(facts, await f.ReadFactsAsync());
        Check.Equal(next.InstanceId, LocalItemRules.All(f.Assets).Single(r => r.Location == 0 && r.Slot == 9).InstanceId);
        await Send(13, false, "Disassembled");
        await f.Reconnect(Guid.NewGuid());
        Check.True(f.Assets.Weapons.IsEmpty);
        Check.Equal(12L, f.Assets.Items.Where(r => r.Template.TemplateId == 10).Sum(r => (long)r.Count));
    }
}

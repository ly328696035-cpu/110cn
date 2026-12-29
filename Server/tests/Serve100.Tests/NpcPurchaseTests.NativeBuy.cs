using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class NpcPurchaseTests
{
    private static async Task NativePurchases(ushort opcode, bool ordinary, bool wrap)
    {
        var bootstrap = new SaleBootstrap();
        await using var session = new GameSession(8, bootstrap);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        var now = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);
        var catalog = Catalog();
        await Seed(f, catalog, now);
        bootstrap.Fixture = f;
        bootstrap.Commerce = ordinary
            ? new LocalCommerceExecutor(f.AssetsStore, new MaterialShop(new LocalNpcOffer(10, 7, false)),
                new CommerceIntegrationTests.Items(), f.Executor(), clock: () => now)
            : new LocalCommerceExecutor(f.AssetsStore, catalog, new Items(Offer(catalog, f.Account.Selected!)),
                f.Executor(), clock: () => now);
        await session.SubmitAsync(new ObserveFrameCommand("SeedSale"));
        var handlers = Client110QuestsCommerceModule.BuildCommandHandlers(f.Catalog);
        var sequence = new NativeRequestSequence();
        long gold = f.Assets.Gold;
        uint Quantity(uint id) => checked((uint)LocalItemRules.All(f.Assets)
            .Where(r => r.Template.TemplateId == id).Sum(r => (long)r.Count));
        var initial = (Quantity(10), Quantity(11), Quantity(12));
        async Task<byte[]> Send(ushort seq, uint count, string expected, ushort? kind = null, bool otherInput = false)
        {
            ushort op = kind ?? opcode;
            var body = new PacketWriter(19).U32(10).U32(count).U32(2).U32(1);
            if (op == 21) body.U8(otherInput ? (byte)1 : (byte)0);
            else if (otherInput) body.U8(0).U16(121);
            var replies = new List<WirePacket>();
            var position = sequence.Observe(seq);
            var route = new RouteContext(session, (bytes, _) =>
            {
                replies.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { NativeRequestPosition = position, NativeRequestIsNew = sequence.IsNew, Client110Bridge = true };
            var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, op, seq, false, body.Bytes(), []);
            long beforeGold = f.Assets.Gold;
            uint beforeCost = Quantity(11), beforeProduct = Quantity(10);
            var result = await handlers[op].HandleAsync(packet, route, default);
            f.Sync(session);
            Check.True(result.Outcome == "Client110Commerce" + expected,
                $"C{op} #{position} expected {expected}, got {result.Outcome} {result.Detail}. "
                + $"Gold {beforeGold}->{f.Assets.Gold}, material {beforeCost}->{Quantity(11)}, product {beforeProduct}->{Quantity(10)}");
            var ack = replies.Single(p => p.Class == 1 && p.Opcode == 21 && p.Sequence == seq);
            Check.Equal(expected == "Rejected" ? (byte)0 : (byte)1, ack.Body[0]);
            if (expected == "Rejected") Check.Equal(1, replies.Count);
            return ack.Body;
        }
        const ushort first = 77;
        var receipt = await Send(first, 1, "Bought");
        long revision = f.Assets.Revision;
        Check.Bytes(receipt, await Send(first, 1, "Replayed"));
        Check.Equal(revision, f.Assets.Revision);
        if (wrap)
        {
            for (int i = 1; i <= ushort.MaxValue; i++) sequence.Observe(unchecked((ushort)(first + i)));
            var second = await Send(first, 1, "Bought");
            Check.Bytes(second, await Send(first, 1, "Replayed"));
        }
        else
        {
            string saved = await f.ReadFactsAsync();
            if (ordinary)
            {
                await Send(first, 2, "Rejected");
                Check.Bytes(receipt, await Send(first, 1, "Replayed"));
                Check.Equal(saved, await f.ReadFactsAsync());
            }
            var second = await Send(first + 1, 1, "Bought");
            saved = await f.ReadFactsAsync();
            await Send(first, 1, "Rejected");
            await Send(first + 1, 2, "Rejected");
            await Send(first + 1, 1, "Rejected", otherInput: true);
            await Send(first + 1, 1, "Rejected", opcode == 21 ? (ushort)742 : (ushort)21);
            Check.Bytes(second, await Send(first + 1, 1, "Replayed"));
            Check.Equal(saved, await f.ReadFactsAsync());
        }
        Check.Equal(revision + 1, f.Assets.Revision);
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(initial.Item1 + 2u, Quantity(10));
        Check.Equal(initial.Item2 - (ordinary ? 0u : 6u), Quantity(11));
        Check.Equal(initial.Item3 - (ordinary ? 0u : 4u), Quantity(12));
        if (ordinary) Check.Equal(gold - 14, f.Assets.Gold);
    }

    private static async Task NativeCashPurchases(bool wrap)
    {
        var bootstrap = new SaleBootstrap();
        await using var session = new GameSession(8, bootstrap);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        var now = DateTimeOffset.FromUnixTimeSeconds(2_000_000_000);
        var catalog = new CashCouponPurchaseTests.Catalog();
        const uint coupon = CashCouponPurchaseTests.Coupon;
        var seeded = LocalAssetMutations.PlanChange(f.Account, f.Assets, [],
            [LocalGiftBoxRules.Grant(CashCouponPurchaseTests.Template(coupon), 4, now)], new(Cera: 100));
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        bootstrap.Fixture = f;
        bootstrap.Commerce = new LocalCommerceExecutor(f.AssetsStore, catalog, new CashCouponPurchaseTests.CouponItems(),
            f.Executor(), clock: () => now);
        await session.SubmitAsync(new ObserveFrameCommand("SeedSale"));
        var handler = Client110MallGiftModule.Routes([], catalog, clock: () => now).Single(r => r.Key.Opcode == 64).Value;
        var sequence = new NativeRequestSequence();
        var source = f.Assets.Items.Single(i => i.Template.TemplateId == coupon);
        var line = CashCouponPurchaseTests.Line(slot: source.Slot);
        long initial = f.Assets.Cera;
        async Task<byte[]> Send(ushort seq, string expected, bool altered = false)
        {
            var body = altered ? CashCouponPurchaseTests.Body(line, line) : CashCouponPurchaseTests.Body(line);
            var replies = new List<WirePacket>();
            var position = sequence.Observe(seq);
            var route = new RouteContext(session, (bytes, _) =>
            {
                replies.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { NativeRequestPosition = position, NativeRequestIsNew = sequence.IsNew, Client110Bridge = true };
            var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 64, seq, false, body, []);
            long beforeCera = f.Assets.Cera;
            var result = await handler.HandleAsync(packet, route, default);
            f.Sync(session);
            Check.True(result.Outcome == "Client110CashBuy" + expected,
                $"C64 #{position} expected {expected}, got {result.Outcome} {result.Detail}. Cera {beforeCera}->{f.Assets.Cera}");
            var ack = replies.Single(p => p.Class == 1 && p.Opcode == 64 && p.Sequence == seq);
            if (expected == "Rejected") Check.Equal(1, replies.Count);
            else
                Check.Bytes(LocalEntryPackets.AccountWallet(f.Assets.Cera),
                    replies.Single(p => p.Class == 0 && p.Opcode == 53 && p.Sequence == seq).Body);
            return ack.Body;
        }
        const ushort first = 88;
        var receipt = await Send(first, "CashBought");
        long revision = f.Assets.Revision;
        Check.Bytes(receipt, await Send(first, "Replayed"));
        Check.Equal(revision, f.Assets.Revision);
        if (wrap)
        {
            for (int i = 1; i <= ushort.MaxValue; i++) sequence.Observe(unchecked((ushort)(first + i)));
            await Send(first, "CashBought");
        }
        else
        {
            sequence.Observe(first + 1);
            await session.SubmitAsync(new LocalQuestAcceptCommand(3158));
            f.Sync(session);
            Check.True(f.Account.Selected!.Gameplay.Quests.Active.ContainsKey(3158) && f.Assets.Revision > revision);
            revision = f.Assets.Revision;
            string saved = await f.ReadFactsAsync();
            await Send(first, "Rejected");
            Check.Equal(saved, await f.ReadFactsAsync());
            var second = await Send(first + 2, "CashBought");
            saved = await f.ReadFactsAsync();
            await Send(first + 2, "Rejected", altered: true);
            await Send(first, "Rejected");
            Check.Bytes(second, await Send(first + 2, "Replayed"));
            Check.Equal(saved, await f.ReadFactsAsync());
        }
        Check.Equal(revision + 1, f.Assets.Revision);
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(initial - 14, f.Assets.Cera);
        Check.Equal(2u, f.Assets.Items.Single(i => i.InstanceId == source.InstanceId).Count);
        Check.Equal(2, f.Assets.Items.Count(i => i.Template.TemplateId == CashCouponPurchaseTests.Reward));
        if (!wrap) Check.True(f.Account.Selected!.Gameplay.Quests.Active.ContainsKey(3158));
    }
}

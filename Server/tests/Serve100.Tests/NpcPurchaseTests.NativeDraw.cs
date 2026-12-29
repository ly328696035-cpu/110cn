using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class NpcPurchaseTests
{
    // Use one real 110CN sewing entry so the SQL pack has a deterministic destination.
    private sealed class OneSewingReward(Client110SewingMachineCatalog data) : ILocalSewingMachineCatalog
    {
        public int Rolls;
        public LocalSewingMachineDefinition? FindSewingMachine(uint template)
        {
            if (data.FindSewingMachine(template) is not { } def) return null;
            var group = def.Groups.First(g => !g.IsAvatar);
            var entry = group.Entries.First();
            return def with { Groups = [group with { Entries = [entry], TotalWeight = entry.Weight }], TotalRate = group.Rate };
        }
        public LocalItemTemplate? ResolveStackableReward(uint template)
        {
            Rolls++;
            return data.ResolveStackableReward(template);
        }
        public LocalAvatarBoxProduct? ResolveAvatarReward(uint template) => throw new InvalidOperationException();
    }

    private static async Task NativeDraw(string pvf, string profile, ushort opcode, uint id)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var bootstrap = new SaleBootstrap();
        await using var session = new GameSession(8, bootstrap);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        await f.Save(f.Account.Selected! with { Level = 110 });
        var now = DateTimeOffset.FromUnixTimeSeconds(1_680_000_000);
        var catalog = new LocalCommerceCatalog(provider);
        var items = new LocalPvfItemTemplates(provider);
        LocalItemTemplate source;
        LocalItemTemplate? key = null;
        uint reward = 0, cost = 0;
        int draws = 0;
        string route;
        OneSewingReward? sewing = null;
        bootstrap.Fixture = f;
        if (id == 7254)
        {
            var lottery = new LocalPvfLotteryCatalog(provider);
            source = lottery.FindLottery(id)!.Gift.Template;
            bootstrap.Commerce = new LocalLotteryExecutor(f.AssetsStore, lottery, f.Executor(), () => now,
                random: _ => { draws++; return 54618; });
            route = "Client110Lottery";
        }
        else if (id == 10332867)
        {
            catalog.PrepareGiftBoxes([id], items);
            source = catalog.FindGiftBox(id)!.Template;
            bootstrap.Commerce = new LocalRuneGiftExecutor(f.AssetsStore, catalog,
                new LocalCommerceExecutor(f.AssetsStore, catalog, items, f.Executor(), clock: () => now));
            route = "Client110RuneGift";
        }
        else if (id == LocalSewingMachineConstants.SewingMachineTemplateId)
        {
            sewing = new(new Client110SewingMachineCatalog(provider));
            var def = sewing.FindSewingMachine(id)!;
            source = def.Source;
            key = def.Key;
            cost = def.KeyCount;
            reward = def.Groups.Single().Entries.Single().ItemId;
            bootstrap.Commerce = new LocalSewingMachineExecutor(f.AssetsStore, sewing, f.Executor(), () => now);
            route = "Client110SewingMachine";
        }
        else
        {
            var relic = new LocalPvfRandomBoxCatalog(provider);
            Check.Equal(1, relic.Prepare([id]));
            var def = relic.FindRandomBox(id)!;
            source = def.Source;
            key = def.Key;
            reward = def.Reward.TemplateId;
            cost = 1;
            bootstrap.Commerce = new LocalRandomBoxExecutor(f.AssetsStore, relic, f.Executor(), () => now,
                activities: [def.UsableEvent]);
            route = opcode == 208 ? "Client110RandomBoxSingle" : "Client110RandomBox";
        }
        const int uses = 3;
        ushort each = (ushort)(opcode == 1122 ? 2 : 1);
        uint supplied = (uint)uses * each;
        var grant = LocalGiftBoxRules.Grant(source, supplied, now);
        var seeded = LocalAssetMutations.PlanChange(f.Account, f.Assets, [],
            key is null ? [grant] : [grant, LocalGiftBoxRules.Grant(key, supplied * cost, now)], new());
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        await session.SubmitAsync(new ObserveFrameCommand("SeedSale"));
        var handler = Client110MallGiftModule.Routes([], catalog, clock: () => now).Single(r => r.Key.Opcode == opcode).Value;
        ushort slot = f.Assets.Items.Single(i => i.Template.TemplateId == id).Slot;
        ushort keySlot = key is null ? (ushort)0 : f.Assets.Items.Single(i => i.Template.TemplateId == key.TemplateId).Slot;
        byte[] body = opcode switch
        {
            27 => new PacketWriter(4).U16(0).U16(slot).Bytes(),
            208 => new PacketWriter(5).U8(0).U16(slot).U16(keySlot).Bytes(),
            _ => new PacketWriter(15).U8(0).U16(slot).U32(id).U16(keySlot).U32(key!.TemplateId).U16(each).Bytes()
        };
        var sequence = new NativeRequestSequence();
        uint Count(uint item) => LocalItemRules.All(f.Assets).Where(r => r.Template.TemplateId == item)
            .Aggregate(0u, (sum, r) => checked(sum + r.Count));

        async Task Open(ushort seq, string status)
        {
            int replies = 0;
            long position = sequence.Observe(seq);
            var routeContext = new RouteContext(session, (bytes, _) =>
            {
                var frame = PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient);
                if (frame.Class == 1 && frame.Opcode == opcode && frame.Sequence == seq) replies++;
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { NativeRequestPosition = position, NativeRequestIsNew = sequence.IsNew, Client110Bridge = true };
            var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, seq, false, body, []);
            uint count = Count(id);
            var result = await handler.HandleAsync(packet, routeContext, default);
            f.Sync(session);
            string expected = route + status;
            Check.True(result.Outcome == expected,
                $"C{opcode} #{position} {id} expected {expected}, got {result.Outcome} {result.Detail}. Remaining {count}->{Count(id)}");
            Check.Equal(1, replies);
        }

        string opened = id == 10332867 ? "PackageOpened" : "Opened";
        string replay = id == 10332867 ? "Replayed" : "Replay";
        long revision = f.Assets.Revision;
        await Open(51, opened);
        await Open(51, replay);
        await Open(52, opened);
        var saved = await f.ReadFactsAsync();
        await Open(51, "Rejected");
        Check.Equal(saved, await f.ReadFactsAsync());
        await Open(52, replay);
        Check.Equal(revision + 2, f.Assets.Revision);
        Check.Equal((uint)each, Count(id));
        if (key is not null) Check.Equal(cost * each, Count(key.TemplateId));
        if (id == 7254) Check.Equal(2, draws);
        if (sewing is not null) Check.Equal(2, sewing.Rolls);

        for (int i = 1; i <= ushort.MaxValue; i++) sequence.Observe(unchecked((ushort)(52 + i)));
        await Open(52, opened);
        if (opcode == 27) await Open(52, replay);
        Check.Equal(revision + uses, f.Assets.Revision);
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(0u, Count(id));
        if (key is not null) Check.Equal(0u, Count(key.TemplateId));
        if (reward != 0) Check.Equal(supplied, Count(reward));
        if (id == 7254) Check.Equal(uses, draws);
        if (sewing is not null) Check.Equal(uses, sewing.Rolls);
        if (opcode == 27)
        {
            var added = f.Account.Selected!.Gameplay.SpecialAssets.Items
                .Where(i => id == 7254 ? i.Template.TemplateId == 63006 : i.Template.Kind == LocalSpecialItemKind.RuneStone);
            Check.Equal(uses, added.Select(i => i.InstanceId).Distinct().Count());
        }
    }
}

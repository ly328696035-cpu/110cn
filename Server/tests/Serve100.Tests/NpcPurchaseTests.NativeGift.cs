using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class NpcPurchaseTests
{
    private static async Task NativeGift(string pvf, string profile, ushort opcode, bool wrap, bool batch = false)
    {
        uint template = batch ? 10341839u : opcode == 160 ? 490714231u : 490708020u;
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalCommerceCatalog(provider);
        var items = new LocalPvfItemTemplates(provider);
        catalog.PrepareGiftBoxes([template], items);
        var definition = catalog.FindGiftBox(template)!;
        Check.Equal(opcode, definition.RequestOpcode);
        var bootstrap = new SaleBootstrap();
        await using var session = new GameSession(8, bootstrap);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        await f.Save(f.Account.Selected! with { Level = 110 });
        var now = DateTimeOffset.FromUnixTimeSeconds(1_680_000_000);
        var seeded = LocalAssetMutations.PlanGrant(f.Account, f.Assets,
            LocalGiftBoxRules.Grant(definition.Template, batch ? 6u : 3u, now));
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        bootstrap.Fixture = f;
        bootstrap.Commerce = new LocalCommerceExecutor(f.AssetsStore, catalog, items, f.Executor(), clock: () => now);
        await session.SubmitAsync(new ObserveFrameCommand("SeedSale"));
        var handler = opcode == 160
            ? Client110MallGiftModule.Routes([], catalog, clock: () => now).Single(r => r.Key.Opcode == opcode).Value
            : Client110FestivalItemsModule.BuildCommandHandlers(
                Client110FestivalCatalog.LoadFromDirectory(Path.Combine(AppContext.BaseDirectory, "Data", "110CN")),
                null, () => now, commerce: catalog)[opcode];
        var source = f.Assets.Items.Single(i => i.Template.TemplateId == template);
        var body = batch ? new PacketWriter(8).U16(source.Slot).U32(2).U8(0).U8(0).Bytes()
            : opcode == 160 ? new PacketWriter(6).U16(source.Slot).U32(1).Bytes()
            : new PacketWriter(3).U16(source.Slot).U8(0).Bytes();
        var sequence = new NativeRequestSequence();
        uint Remaining() => f.Assets.Items.SingleOrDefault(r => r.InstanceId == source.InstanceId)?.Count ?? 0;
        async Task<byte[]> Open(ushort seq, string expected)
        {
            var replies = new List<WirePacket>();
            long position = sequence.Observe(seq);
            var route = new RouteContext(session, (bytes, _) =>
            {
                replies.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { NativeRequestPosition = position, NativeRequestIsNew = sequence.IsNew, Client110Bridge = true };
            var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, seq, false, body, []);
            uint count = Remaining();
            var result = await handler.HandleAsync(packet, route, default);
            f.Sync(session);
            string prefix = opcode == 160 ? "Client110GiftBox" : "Client110CashPackage";
            Check.True(result.Outcome == prefix + expected,
                $"C{opcode} #{position} {template} expected {expected}, got {result.Outcome} {result.Detail}. Remaining {count}->{Remaining()}");
            return replies.Single(p => p.Class == 1 && p.Opcode == opcode && p.Sequence == seq).Body;
        }
        const ushort first = 51;
        var receipt = await Open(first, "PackageOpened");
        Check.Equal(batch ? 4u : 2u, Remaining());
        long revision = f.Assets.Revision;
        Check.Bytes(receipt, await Open(first, "Replayed"));
        Check.Equal(revision, f.Assets.Revision);
        if (wrap)
        {
            for (int i = 1; i <= ushort.MaxValue; i++) sequence.Observe(unchecked((ushort)(first + i)));
            await Open(first, "PackageOpened");
        }
        else
        {
            var next = await Open(first + 1, "PackageOpened");
            string saved = await f.ReadFactsAsync();
            await Open(first, "Rejected");
            Check.Equal(saved, await f.ReadFactsAsync());
            Check.Bytes(next, await Open(first + 1, "Replayed"));
        }
        Check.Equal(batch ? 2u : 1u, Remaining());
        Check.Equal(revision + 1, f.Assets.Revision);
        var committed = f.Assets;
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(batch ? 2u : 1u, Remaining());
        if (batch)
        {
            Check.Equal(4u, f.Assets.Items.Single(i => i.Template.TemplateId == 10341836 && i.Location == 44).Count);
            var receipts = f.Assets.Receipts.Values.Where(r => r.Key.StartsWith("gift-batch:v1:", StringComparison.Ordinal)).ToArray();
            Check.Equal(2, receipts.Length);
            foreach (var entry in receipts)
            {
                Check.True(!entry.Input.Contains("NativeRequest", StringComparison.Ordinal));
                Check.Equal(committed.Receipts[entry.Key].Input, entry.Input);
            }
        }
        else if (opcode == 160)
            Check.Equal(4u, f.Assets.Items.Single(i => i.Template.TemplateId == 490714282 && i.Location == 45).Count);
        foreach (var row in LocalItemRules.All(committed))
            Check.True(LocalItemRules.Same(row, LocalItemRules.All(f.Assets).Single(r => r.InstanceId == row.InstanceId)));
    }
}

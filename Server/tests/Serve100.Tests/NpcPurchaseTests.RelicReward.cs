using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class NpcPurchaseTests
{
    private static async Task RelicReward(string path, string profile, ushort count, bool outside)
    {
        using var provider = new PvfResourceProvider(path, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var sourceCatalog = new LocalPvfRandomBoxCatalog(provider);
        Check.Equal(1, sourceCatalog.Prepare([490018195]));
        var source = sourceCatalog.FindRandomBox(490018195)!;
        Check.Equal(490018197u, source.Reward.TemplateId);
        var catalog = new LocalPvfAncientHeroLuckyBoxCatalog(provider);
        catalog.Prepare(sourceCatalog.Templates.Select(i => i.TemplateId));
        var towns = new LocalTownRoutes(provider) { RelaxedClient110QuestGates = true };
        towns.Prepare();
        var now = DateTimeOffset.UtcNow;
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        var position = outside ? new LocalTownPoint(38, 0, 100, 100, 5) : towns.RoomEntryPoint;
        await f.Position(position.Town, position.Area, position.X, position.Y);
        await f.Save(f.Account.Selected! with { Level = 110 });
        Check.True(towns.AllowsPosition(f.Account.Selected!, position));
        Check.Equal(!outside, towns.IsRoom(position.Town, position.Area));
        var ready = LocalAssetMutations.PlanChange(f.Account, f.Assets, [],
            [LocalGiftBoxRules.Grant(source.Source, count, now), LocalGiftBoxRules.Grant(source.Key, count, now)], new());
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, ready, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        int draws = 0;
        var random = new Random(4);
        var opener = new LocalAncientHeroLuckyBoxExecutor(f.AssetsStore, catalog, towns, f.Executor(),
            () => now, maximum => { draws++; return random.NextInt64(maximum); });
        var keyed = new LocalRandomBoxExecutor(f.AssetsStore, sourceCatalog, opener, () => now);
        await using var session = new GameSession(10, new NotebookOwner(f, keyed));
        await f.Reconnect(session.Id);
        await session.SubmitAsync(new ObserveFrameCommand("EnterJarTown"));
        var routes = LocalAncientHeroLuckyBoxModule.Routes(Client110MallGiftModule.Routes([]));
        var sequence = new NativeRequestSequence();
        ushort Slot(uint template) => f.Assets.Items.Single(i => i.Template.TemplateId == template).Slot;
        async Task<byte[]> Send(ushort opcode, ushort seq, byte[] body, string expected)
        {
            var frames = new List<WirePacket>();
            long position = sequence.Observe(seq);
            var route = new RouteContext(session, (raw, _) =>
            {
                frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { NativeRequestPosition = position, NativeRequestIsNew = sequence.IsNew, Client110Bridge = true };
            var frame = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, seq, false, body, []);
            var result = await routes.Single(p => p.Key.Opcode == opcode).Value.HandleAsync(frame, route, default);
            f.Sync(session);
            Check.True(result.Outcome == expected,
                $"C{opcode} #{position} expected {expected}, got {result.Outcome} {result.Detail}. " +
                catalog.Unavailable.GetValueOrDefault(490018197u));
            return frames.Single(p => p.Class == 1 && p.Opcode == opcode && p.Sequence == seq).Body;
        }
        byte[] obtain = new PacketWriter(15).U8(0).U16(Slot(source.Source.TemplateId)).U32(source.Source.TemplateId)
            .U16(Slot(source.Key.TemplateId)).U32(source.Key.TemplateId).U16(count).Bytes();
        await Send(1122, 80, obtain, "Client110RandomBoxOpened");
        var item = f.Assets.Items.Single(i => i.Template.TemplateId == 490018197);
        Check.Equal((uint)count, item.Count);
        Check.True(!f.Assets.Items.Any(i => i.Template.TemplateId is 490018195 or 490018196));
        string facts = await f.ReadFactsAsync();
        byte mode = (byte)(count == 1 ? 0 : 1);
        int selected = mode == 0 ? 0 : 4;
        byte[] prefix = Enumerable.Range(1, 13).Select(n => (byte)n).ToArray();
        byte[] request = new PacketWriter(24).Raw(prefix).U8(mode).U16(item.Slot).U32(490018197).I32(selected).Bytes();
        await Send(2039, 81, request[..20], "LocalAncientHeroLuckyBoxRejected");
        Check.Equal(facts, await f.ReadFactsAsync());
        Check.Equal(0, draws);
        if (outside)
        {
            await Send(1829, 82, request, "LocalAncientHeroLuckyBoxRejected");
            Check.Equal(facts, await f.ReadFactsAsync());
            Check.Equal(0, draws);
            await f.Reconnect(Guid.NewGuid());
            Check.True(LocalItemRules.Same(item, f.Assets.Items.Single(i => i.InstanceId == item.InstanceId)));
            return;
        }
        var account = f.Account;
        var original = f.Assets;
        // The active owner's channel scene takes precedence over the saved Seria room.
        var visitor = account with { Phase = LocalEntryPhase.Selected };
        var lobby = new LocalChannelTownScene(account.OwnerGuid, account.Epoch, account.Selected!.Id,
            new LocalTownPoint(126, 1, 500, 330, 5)) { ChannelId = 69, RelaxedClient110Admission = true };
        var channelRoom = lobby with { Position = lobby.Position with { Area = 0 } };
        Check.True(LocalChannelTownScene.ReadyTown(visitor, lobby) && !lobby.IsSeriaRoom);
        Check.True(LocalChannelTownScene.ReadyTown(visitor, channelRoom) && channelRoom.IsSeriaRoom);
        var roomRequest = new LocalAncientHeroLuckyBoxOpenCommand(82, mode, item.Slot, 490018197, selected);
        int blockedDraws = 0;
        Check.Throws<InvalidDataException>(() => LocalAncientHeroLuckyBoxRules.Plan(visitor, original, roomRequest,
            catalog, towns, now, _ => { blockedDraws++; return 0; }, lobby));
        Check.Equal(0, blockedDraws);
        var roomPlan = LocalAncientHeroLuckyBoxRules.Plan(visitor, original, roomRequest,
            catalog, towns, now, new Random(4).NextInt64, channelRoom);
        Check.Equal((int)count, roomPlan.Results.Length);
        var response = await Send(1829, 82, request, "LocalAncientHeroLuckyBoxOpened");
        var plan = LocalAncientHeroLuckyBoxRules.Plan(account, original, new(82, mode, item.Slot, 490018197, selected),
            catalog, towns, now, new Random(4).NextInt64);
        Check.True(plan.Results.SequenceEqual(roomPlan.Results));
        Check.Equal(45, plan.Definition.Rewards.Values.Sum(g => g.Length));
        Check.Equal(2, plan.Definition.LimitedRewards.Length);
        Check.Equal(194, response.Length);
        Check.Bytes(LocalAncientHeroLuckyBoxPackets.Opened(mode, selected, (int)plan.Assets.TreasureGauge,
            plan.Results.Select(r => new LocalAncientHeroLuckyBoxReward(
                r.BoxType, r.ResultGrade, r.TemplateId, r.Count, r.LimitedTemplateId, r.LimitedCount)).ToArray()), response);
        int prior = draws;
        Check.True(prior > 0);
        var saved = await f.ReadFactsAsync();
        await Send(1829, 82, request, "LocalAncientHeroLuckyBoxReplay");
        Check.Equal(prior, draws);
        Check.Equal(saved, await f.ReadFactsAsync());
        var committed = f.Assets;
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(plan.Assets.TreasureGauge, f.Assets.TreasureGauge);
        Check.True(!f.Assets.Items.Any(i => i.InstanceId == item.InstanceId));
        foreach (var row in LocalItemRules.All(committed))
            Check.True(LocalItemRules.Same(row, LocalItemRules.All(f.Assets).Single(i => i.InstanceId == row.InstanceId)));
    }
}

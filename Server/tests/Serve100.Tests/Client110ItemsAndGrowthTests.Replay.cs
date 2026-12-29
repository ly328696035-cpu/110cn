using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110ItemsAndGrowthTests
{
    internal static async Task CrystalReplayMySql(string pvf, string profile)
    {
        const uint crystal = 10336286;
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new Client110GrowthCatalog(provider, items);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Save(f.Account.Selected! with { Level = 110 });
        var seed = LocalAssetMutations.PlanChange(f.Account, f.Assets, [],
            [TimedEquipment(catalog), LocalGiftBoxRules.Grant(items.Get(crystal)!, 8, TimedGrant)], new());
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seed, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }

        int draws = 0;
        var executor = new LocalClient110GrowthExecutor(f.AssetsStore, catalog, new SeedOnlyExecutor(),
            () => TimedGrant.ToUnixTimeSeconds(), () => 100 + ++draws);
        await using var session = new GameSession(32, executor);
        await f.Reconnect(session.Id);
        await session.SubmitAsync(new SeedCommand(f.Account, f.Assets));
        var target = f.Assets.Items.Single(r => r.Template.TemplateId == TimedCoat);
        var stack = f.Assets.Items.Single(r => r.Template.TemplateId == crystal);
        var body = new PacketWriter(21).Raw(new byte[13]).U8(0).U16(target.Slot).U32(TimedCoat).U8(0).Bytes();
        var replies = new List<WirePacket>();
        var handler = Client110GrowthModule.BuildCommandHandlers()[2053];
        var context = new RouteContext(session, (raw, _) =>
        {
            replies.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        var counter = new NativeRequestSequence();
        int accepted = 0;
        async Task Send(ushort op, ushort seq, bool fresh)
        {
            replies.Clear();
            string before = await f.ReadFactsAsync();
            var ctx = context with { NativeRequestPosition = counter.Observe(seq), NativeRequestIsNew = counter.IsNew };
            Check.True(ctx.NativeRequestIsNew == fresh);
            if (op == 507)
                await Client110GrowthModule.HandleCrystalAction507Async(
                    new(stack.Slot, 0, 0, 324, (uint)target.Slot << 16, 0), seq, ctx, default);
            else
                await handler.HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer, 1, op, seq, false, body, body),
                    ctx, default);

            var ack = replies.Single(p => p.Class == 1 && p.Opcode == op);
            Check.Equal(seq, ack.Sequence);
            Check.Equal(fresh ? (byte)1 : (byte)0, ack.Body[0]);
            f.Sync(session);
            if (fresh)
            {
                ++accepted;
                Check.True(replies.Any(p => p.Opcode == 14) && replies.Count(p => p.Opcode == 2429) == 1);
                Check.Equal(op == 507 ? (ushort)14 : op, replies.Last().Opcode);
            }
            else
            {
                Check.Equal(1, replies.Count);
                Check.Equal(before, await f.ReadFactsAsync());
            }
            Check.Equal(accepted, draws);
            Check.Equal(8u - (uint)accepted, f.Assets.Items.Single(r => r.InstanceId == stack.InstanceId).Count);
        }

        await Send(2053, 65534, true);
        await Send(2053, 65534, false);
        await Send(507, 65535, true);
        await Send(507, 65535, false);
        await Send(2053, 0, true);
        await Send(507, 65534, false);
        await Send(2053, 65535, false);
        await Send(507, 1, true);
        var saved = f.Assets.Items.Single(r => r.InstanceId == target.InstanceId);
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(4u, f.Assets.Items.Single(r => r.InstanceId == stack.InstanceId).Count);
        Check.True(LocalItemRules.Same(saved, f.Assets.Items.Single(r => r.InstanceId == target.InstanceId)));
    }
}

using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EquipmentBookTests
{
    private static async Task GrowthReplay()
    {
        var store = new InMemoryCommerceStore();
        int draws = 0;
        var executor = new LocalClient110GrowthExecutor(store, DragonCatalog(), new SeedOnlyExecutor(),
            () => 1_700_000_000, () => 7 + draws++);
        await using var session = new GameSession(16, executor);
        var account = ReadyAccount() with { OwnerGuid = session.Id };
        var weapon = MakeEquip(101001101, 0, 9, LocalItemKind.Weapon, 12, 110,
            fusion: new LocalAmalgamationState(101001067) { Group = 7 }, bakalOpt0: 1, bakalOpt1: 2, bakalOpt2: 120);
        var before = MakeAssets(account, 0, weapon, MakeStack(10340761, 121, 2));
        store.Seed(session.Id, before);
        await session.SubmitAsync(new MistSeedCommand([account, before]));

        var sent = new List<WirePacket>();
        var counter = new NativeRequestSequence();
        var handlers = Client110GrowthModule.BuildCommandHandlers();
        var roll = new PacketWriter(19).Raw(new byte[13]).U8(0).U16(9).U8(0).U16(121).Bytes();
        byte[] Confirm(byte mode) => new PacketWriter(20).Raw(new byte[13]).U16(9).U32(101001101).U8(mode).Bytes();
        async Task Send(ushort op, ushort seq, byte[] body, bool fresh)
        {
            sent.Clear();
            var context = GrowthContext(session, sent) with
            {
                NativeRequestPosition = counter.Observe(seq),
                NativeRequestIsNew = counter.IsNew
            };
            Check.True(context.NativeRequestIsNew == fresh);
            await handlers[op].HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer, 1, op, seq, false, body, body),
                context, default);
            var ack = sent.Single(p => p.Class == 1 && p.Opcode == op);
            Check.Equal(seq, ack.Sequence);
            Check.Equal(fresh ? (byte)1 : (byte)0, ack.Body[0]);
            Check.Equal(!fresh ? 3 : op == 2091 ? 8 : 1, ack.Body.Length);
            if (!fresh) Check.Equal(1, sent.Count);
        }

        await Send(2091, 88, roll, true);
        var pending = session.Snapshot.Get<LocalBakalPendingRoll>()!;
        var paid = session.Snapshot.Get<LocalAssetsSnapshot>()!;
        Check.Equal(1u, paid.Items.Single(i => i.Template.TemplateId == 10340761).Count);
        Check.Equal(weapon.InstanceId, pending.WeaponInstanceId);
        await Send(2091, 88, roll, false);
        await Send(2092, 88, Confirm(0), false);
        await Send(2092, 87, Confirm(1), false);
        Check.Equal(1, draws);
        Check.Equal(1, store.GrowthWrites);
        Check.Equal(pending, session.Snapshot.Get<LocalBakalPendingRoll>()!);
        Check.True(LocalItemRules.SameAssets(paid, await store.ReadAssetsAsync(account, default)));
        await Send(2092, 89, Confirm(0), true);
        Check.Equal(2, store.GrowthWrites);
        Check.True(session.Snapshot.Get<LocalBakalPendingRoll>()?.WeaponInstanceId == Guid.Empty);
        var saved = await store.ReadAssetsAsync(account, default);
        var actual = LocalItemRules.All(saved).Single(i => i.InstanceId == weapon.InstanceId);
        Check.Equal(pending.CandidateOption2, actual.Raw119[116]);
        await Send(2091, 88, roll, false);
        Check.Equal(2, draws);
        Check.True(LocalItemRules.SameAssets(saved, await store.ReadAssetsAsync(account, default)));
    }
}

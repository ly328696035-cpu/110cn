using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EquipmentCraftTests
{
    private static async Task DevourWeaponStorage(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), new(provider));
        var growth = new Client110GrowthCatalog(provider, items);
        var recipe = catalog.ReadRecipe(10332772);
        var weapon = recipe.WeaponUpgrade!.Weapon;
        Check.Equal(101001047u, weapon.TemplateId);
        Check.Equal(101001027u, recipe.Product.TemplateId);
        var owner = new WorkshopOwner { RecipeDraw = _ => throw new InvalidOperationException("Unexpected recipe roll") };
        await using var session = new GameSession(8, owner);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        owner.Fixture = f;
        var now = DateTimeOffset.UtcNow;
        var seed = LocalAssetMutations.PlanChange(f.Account, f.Assets, [],
            [LocalGiftBoxRules.Grant(items.Get(10332772)!, 1, now),
             LocalGiftBoxRules.Grant(weapon, 1, now, 6754321)], new(), preferQuickSlots: false);
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets,
            f.Account.Selected! with { Level = 105 }, seed, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        LocalItemAsset Item(uint id) => LocalItemRules.All(f.Assets).Single(row => row.Template.TemplateId == id);
        var design = Item(10332772);
        var original = Item(101001047);
        Check.Equal(6754321u, original.Attributes.QualitySeed);
        var command = new LocalClient110RecipeCommand(21, design.Slot, 1, design, recipe, 98765) { Weapon = original };
        var plan = LocalClient110RecipeEnchantExecutor.PlanRecipe(f.Account, f.Assets, command, now);
        using (await f.AssetsStore.PrepareClient110WorkshopAsync(f.Account, f.Assets,
            new(command, plan.Assets, now, null), default)) { }
        Check.True(LocalItemRules.SameAssets(f.Assets, await f.AssetsStore.ReadAssetsAsync(f.Account, default)));

        await session.SubmitAsync(new ObserveFrameCommand("WorkshopBootstrap"));
        var handler = Client110RecipeEnchantModule.Routes(catalog).Single(p => p.Key.Opcode == 25).Value;
        var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 25, 21, false,
            new PacketWriter(11).U32(design.Slot).U8(0).U16(1).U32(0).Bytes(), []);
        var frames = new List<WirePacket>();
        var sequence = new NativeRequestSequence();
        var context = new RouteContext(session, (raw, _) =>
        {
            frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask)
        { Client110Bridge = true, NativeRequestPosition = sequence.Observe(21), NativeRequestIsNew = sequence.IsNew };
        await handler.HandleAsync(packet, context, default);
        f.Sync(session);
        Check.True(frames.Select(p => p.Opcode).SequenceEqual(new ushort[] { 25, 13 }));
        var published = Item(101001027);
        var ack = frames[0].Body;
        Check.Bytes(new PacketWriter(19).U8(1).U8(2).U8(0).U16(design.Slot).U32(1)
            .U8(0).U16(original.Slot).U32(1).U8(1).U8(1).U8(0).Bytes(), ack[..19]);
        var row = ack[19..];
        Check.Bytes(Client110AssetsPackets.ItemRow(LocalAssetsModule.ItemView(published)), row);
        Check.Equal(24048u, BinaryPrimitives.ReadUInt32LittleEndian(row.AsSpan(6)));
        // This is an ordinary fixed-option epic. Bit 6 marks Mist Gear only.
        Check.Equal((byte)0, (byte)(row[119] & 0x40));
        Check.Equal((byte)0, row[166]);
        Check.Bytes(new PacketWriter(8).U16(505).U16(506).U16(40012).U16(40022).Bytes(), row[154..162]);
        Check.Equal(3UL, BinaryPrimitives.ReadUInt64LittleEndian(row.AsSpan(167)));

        await f.Reconnect(Guid.NewGuid());
        var saved = Item(101001027);
        Check.True(LocalItemRules.Same(published, saved));
        Check.True(!LocalItemRules.All(f.Assets).Any(i => i.Template.TemplateId is 10332772 or 101001047));
        Check.Equal((byte)105, saved.Template.MinimumLevel);
        Check.Equal(24048u, saved.Attributes.QualitySeed);
        Check.Equal(new LocalEpic110OptionState(3, 505, 506, 40012, 40022), saved.Attributes.Epic110Options!);
        Check.Equal(1, growth.LevelForExp(saved.Attributes.Epic110Options!.OptionExp));
    }
}

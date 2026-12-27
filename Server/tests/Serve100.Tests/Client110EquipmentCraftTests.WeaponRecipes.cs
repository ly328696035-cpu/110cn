using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EquipmentCraftTests
{
    private static LocalItemAsset RecipeBaseDonor(LocalItemTemplate template, byte enchantStage)
    {
        var row = MakeEquip(template.TemplateId, 0, 9, template.Kind, template.WornSlot, template.MinimumLevel)
            with { Template = template };
        byte forge = template.Kind == LocalItemKind.Weapon ? (byte)5 : (byte)0;
        return LocalEquipmentCraftRules.WithAttributes(row, new(12345, template.MaximumDurability, 10, forge, 2, 37, 3601)
            { EnchantUpgradeCount = enchantStage });
    }

    private static Task WeaponRecipeResources(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), new(provider));
        var account = ReadyAccount();
        var now = DateTimeOffset.UtcNow;
        foreach (uint id in Enumerable.Range(10092904, 9).Select(n => (uint)n))
        {
            var crystal = catalog.ReadRecipe(id);
            Check.Equal(3, crystal.Materials.Length);
            Check.True(crystal.Materials.All(m => m.TemplateId != 10092849 && m.Count == 1));
        }
        foreach (uint id in new uint[] { 490022713, 490025120, 10312801 })
            Check.True(catalog.ReadRecipe(id).Materials.IsEmpty);
        Check.True(catalog.ReadRecipe(10159242).Materials.SequenceEqual([(10159144u, 800u)]));
        foreach (uint id in new uint[] { 490007857, 5210 })
            Check.Throws<InvalidDataException>(() => catalog.ReadRecipe(id));

        var recipe = catalog.ReadRecipe(10308651);
        Check.True(recipe.Materials.SequenceEqual([(10158964u, 10u), (10307438u, 100u)]));
        Check.Equal(10000, recipe.Upgrade!.SuccessRate);
        var weapon = RecipeBaseDonor(recipe.Upgrade.Donor, 2);
        var design = MakeStack(10308651, 65, 1) with { Template = items.Get(10308651)! };
        var cubes = MakeStack(10158964, 121, 10) with { Template = items.Get(10158964)! };
        var fragments = MakeStack(10307438, 122, 100) with { Template = items.Get(10307438)! };
        var before = MakeAssets(account, 0, design, weapon, cubes, fragments);
        var request = new LocalClient110RecipeCommand(42, 65, 1, design, recipe, 572) { Donor = weapon };
        LocalAssetsSnapshot Plan(LocalAssetsSnapshot assets, LocalClient110RecipeCommand command) =>
            LocalClient110RecipeEnchantExecutor.PlanRecipe(account, assets, command, now).Assets;
        var next = Plan(before, request);
        var upgraded = LocalItemRules.All(next).Single();
        Check.Equal(101010954u, upgraded.Template.TemplateId);
        Check.Equal(weapon.Attributes with { QualitySeed = 572, Durability = recipe.Product.MaximumDurability }, upgraded.Attributes);
        Check.Equal((byte)2, upgraded.Raw119[18]);
        Check.True(LocalItemTradeRules.MatchesEquipmentCore(upgraded));
        var proof = new LocalClient110WorkshopPlan(request, next, now, null);
        LocalClient110RecipeEnchantExecutor.ValidatePlan(account, before, proof);
        LocalAssetsRules.ValidateGameplayPlan(account, before, account.Selected!,
            LocalClient110RecipeEnchantExecutor.RestoreEnchantTarget(before, next, proof));
        var forged = LocalItemRules.WithItems(next, [upgraded with { Raw119 = upgraded.Raw119.SetItem(18, 1) }]);
        Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.ValidatePlan(account, before,
            proof with { Assets = forged }));
        Check.Throws<InvalidDataException>(() => Plan(before, request with { Count = 2 }));
        Check.Throws<InvalidDataException>(() => Plan(before, request with { Donor = weapon with { InstanceId = Guid.NewGuid() } }));
        Check.Throws<InvalidDataException>(() => Plan(MakeAssets(account, 0, design, weapon, cubes,
            fragments with { Count = 99 }), request));
        Check.Throws<InvalidDataException>(() => Plan(MakeAssets(account, 0, design, weapon, cubes, fragments,
            weapon with { InstanceId = Guid.NewGuid(), Slot = 10 }), request));
        foreach (var invalid in new[]
        {
            weapon with { Attributes = weapon.Attributes with { Locked = true } },
            weapon with { Attributes = weapon.Attributes with { DisjointRestricted = true } },
            weapon with { Slot = 41 }, weapon with { Detail = [1, 2, 3, 4, 5] },
            weapon with { Raw119 = weapon.Raw119.SetItem(18, 1) },
            weapon with { Template = weapon.Template with { ResourceHash = HashB } }
        })
            Check.Throws<InvalidDataException>(() => Plan(MakeAssets(account, 0, design, invalid, cubes, fragments)
                with { BagExpansion = 0 }, request with { Donor = invalid }));

        foreach (uint id in new uint[] { 10312801, 10303617, 10095704 })
        {
            var probability = catalog.ReadRecipe(id);
            Check.Equal(1000, probability.Upgrade!.SuccessRate);
            var source = MakeStack(id, 65, 1) with { Template = items.Get(id)! };
            var original = RecipeBaseDonor(probability.Upgrade.Donor, 0);
            var input = probability.Materials.Select((m, n) =>
            {
                var template = items.Get(m.TemplateId)!;
                ushort slot = LocalSharedMaterialRules.TrySlot(m.TemplateId, out var shared)
                    ? shared : checked((ushort)(template.FirstBagSlot + n));
                return MakeStack(m.TemplateId, slot, m.Count) with { Template = template };
            });
            var bag = MakeAssets(account, 0, [source, original, .. input]);
            var attempt = new LocalClient110RecipeCommand(33, 65, 1, source, probability, 612) { Donor = original };
            Check.Throws<InvalidDataException>(() => Plan(bag, attempt));
            var won = LocalItemRules.All(Plan(bag, attempt with { Draw = 999 })).Single();
            Check.Equal(probability.Product.TemplateId, won.Template.TemplateId);
            Check.Equal(id == 10312801 ? (byte)0 : (byte)1, won.Attributes.Binding);
            Check.Equal(won.Attributes.Binding, won.Raw119[13]);
            var lost = LocalItemRules.All(Plan(bag, attempt with { Draw = 1000 }));
            Check.True(LocalItemRules.Same(original, lost.Single(i => i.InstanceId == original.InstanceId)));
            uint returned = id switch { 10312801 => 10308622, 10095704 => 10150748, _ => 0 };
            Check.Equal(returned == 0 ? 1 : 2, lost.Length);
            if (returned != 0) Check.Equal(1u, lost.Single(i => i.Template.TemplateId == returned).Count);
        }
        return Task.CompletedTask;
    }

    private static async Task UpgradeRecipeStorage(string pvf, string profile, bool win, uint id = 10095704)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), new(provider));
        var (sourceId, resultId, level) = id switch
        {
            10095704 => (109040072u, 109040073u, 84),
            10303582 => (101000027u, 101000632u, 84),
            10159667 => (101000497u, 101000728u, 90),
            10304471 => (100344513u, 100344527u, 90),
            10304472 => (100352817u, 100352839u, 90),
            10304473 => (100390005u, 100390011u, 90),
            _ => throw new ArgumentOutOfRangeException(nameof(id))
        };
        bool guaranteed = id != 10095704;
        Check.True(!guaranteed || win);
        var recipe = catalog.ReadRecipe(id);
        var upgrade = recipe.Upgrade!;
        Check.Equal(level, recipe.MinimumLevel);
        Check.Equal(sourceId, upgrade.Donor.TemplateId);
        Check.Equal(resultId, recipe.Product.TemplateId);
        Check.Equal(guaranteed ? 10000 : 1000, upgrade.SuccessRate);
        Check.Equal(guaranteed ? 0u : 10150748u, upgrade.FailureMaterial?.TemplateId ?? 0);
        int draws = 0, roll = win ? 999 : 1000;
        var owner = new WorkshopOwner { RecipeDraw = upper => { Check.Equal(10000, upper); draws++; return roll; } };
        await using var session = new GameSession(8, owner);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(session.Id);
        owner.Fixture = f;
        var now = DateTimeOffset.UtcNow;
        var donor = RecipeBaseDonor(upgrade.Donor, 0);
        var grants = recipe.Materials.Select(m => LocalGiftBoxRules.Grant(items.Get(m.TemplateId)!, m.Count, now))
            .Append(LocalGiftBoxRules.Grant(items.Get(id)!, 1, now))
            .Concat(upgrade.FailureMaterial is { } refund ? [LocalGiftBoxRules.Grant(refund, 2, now)] : [])
            .Append(new LocalAssetGrant(donor.Template, 1, donor.Attributes, donor.Raw119)).ToImmutableArray();
        var seed = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], grants, new(), preferQuickSlots: false);
        byte characterLevel = guaranteed ? checked((byte)level) : (byte)110;
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected! with { Level = characterLevel }, seed, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        LocalItemAsset Item(uint templateId) => LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == templateId);
        // Migrated equipment may carry an upgraded card and sockets. Seed an existing
        // instance in this isolated fixture without relaxing ordinary grant rules.
        var existing = Item(upgrade.Donor.TemplateId);
        var enchanted = LocalEquipmentCraftRules.WithAttributes(existing, existing.Attributes with { EnchantUpgradeCount = 2 });
        if (id is 10304471 or 10304472)
            enchanted = WithLukeSocket(enchanted, id == 10304471 ? 10001269 : -1);
        await f.EntryStore.ReleaseOwnerAsync(f.Account.OwnerGuid, default);
        await using (var db = await f.OpenMySqlAsync())
        {
            using var sql = db.CreateCommand();
            sql.CommandText = (donor.Template.Kind == LocalItemKind.Weapon
                ? "UPDATE local_weapon_assets SET attributes_json=@attributes,raw119=@raw WHERE instance_id=@instance; "
                : "UPDATE local_item_assets SET attributes_json=@attributes,raw119=@raw WHERE instance_id=@instance; ")
                + "UPDATE local_entry_characters SET revision=revision+1 WHERE id=@id";
            sql.Parameters.AddWithValue("@attributes", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(enchanted.Attributes));
            sql.Parameters.AddWithValue("@raw", enchanted.Raw119.ToArray());
            sql.Parameters.AddWithValue("@instance", existing.InstanceId.ToString("N"));
            sql.Parameters.AddWithValue("@id", f.Account.Selected!.Id);
            Check.Equal(2, await sql.ExecuteNonQueryAsync());
        }
        await f.Reconnect(session.Id);
        var map = Item(recipe.TemplateId);
        var original = Item(upgrade.Donor.TemplateId);
        Check.True(LocalItemRules.Same(enchanted, original));
        var command = new LocalClient110RecipeCommand(21, map.Slot, 1, map, recipe, 957)
            { Donor = original, Draw = guaranteed ? null : roll };
        var plan = LocalClient110RecipeEnchantExecutor.PlanRecipe(f.Account, f.Assets, command, now);
        var proof = new LocalClient110WorkshopPlan(command, plan.Assets, now, null);
        using (await f.AssetsStore.PrepareClient110WorkshopAsync(f.Account, f.Assets, proof, default)) { }
        Check.True(LocalItemRules.SameAssets(f.Assets, await f.AssetsStore.ReadAssetsAsync(f.Account, default)));
        Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.ValidatePlan(f.Account, f.Assets,
            proof with { Request = command with { Draw = win ? 1000 : 999 } }));

        await session.SubmitAsync(new ObserveFrameCommand("WorkshopBootstrap"));
        var handler = Client110RecipeEnchantModule.Routes(catalog).Single(p => p.Key.Opcode == 25).Value;
        var sequence = new NativeRequestSequence();
        var packet = new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 25, 21, false,
            new PacketWriter(11).U32(map.Slot).U8(0).U16(1).U32(0).Bytes(), []);
        async Task<List<WirePacket>> Send()
        {
            var frames = new List<WirePacket>();
            var context = new RouteContext(session, (raw, _) =>
            {
                frames.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
                return ValueTask.CompletedTask;
            }, (_, _) => ValueTask.CompletedTask)
            { Client110Bridge = true, NativeRequestPosition = sequence.Observe(21), NativeRequestIsNew = sequence.IsNew };
            await handler.HandleAsync(packet, context, default);
            f.Sync(session);
            return frames;
        }
        var frames = await Send();
        Check.Equal((ushort)25, frames[0].Opcode);
        var ack = frames[0].Body;
        Check.Equal((byte)1, ack[0]);
        Check.Equal(plan.Debits.Length, (int)ack[1]);
        for (int index = 0; index < plan.Debits.Length; index++)
        {
            int pos = 2 + 7 * index;
            Check.Equal((byte)0, ack[pos]);
            Check.Equal(plan.Debits[index].Expected!.Slot, BinaryPrimitives.ReadUInt16LittleEndian(ack.AsSpan(pos + 1)));
            Check.Equal(plan.Debits[index].Count, BinaryPrimitives.ReadUInt32LittleEndian(ack.AsSpan(pos + 3)));
        }
        int offset = 2 + 7 * ack[1];
        Check.Equal(win ? (byte)1 : (byte)0, ack[offset]);
        Check.Equal((byte)1, ack[offset + 1]);
        Check.Equal(0, (int)ack[offset + 2]);
        var published = Item(win ? resultId : 10150748u);
        Check.Bytes(Client110AssetsPackets.ItemRow(LocalAssetsModule.ItemView(published)), ack[(offset + 3)..]);
        Check.True(frames.Skip(1).Any(p => p.Class == 0 && p.Opcode == 13));
        var revision = f.Assets.Revision;
        Check.Bytes([0, 4, 0], (await Send()).Single().Body);
        Check.Equal(guaranteed ? 0 : 1, draws);
        Check.Equal(revision, f.Assets.Revision);
        await f.Reconnect(Guid.NewGuid());
        Check.True(!LocalItemRules.All(f.Assets).Any(i => i.Template.TemplateId == id
            || recipe.Materials.Any(m => m.TemplateId == i.Template.TemplateId)));
        if (!guaranteed) Check.Equal(win ? 2u : 3u, Item(10150748).Count);
        else Check.True(!LocalItemRules.All(f.Assets).Any(i => i.Template.TemplateId == 10150748));
        if (win)
        {
            var saved = Item(resultId);
            Check.True(LocalItemRules.Same(published, saved));
            Check.Equal(guaranteed ? (byte)0 : (byte)1, saved.Attributes.Binding);
            Check.Equal(saved.Attributes.Binding, saved.Raw119[13]);
            Check.Equal(donor.Attributes.Forge, saved.Attributes.Forge);
            Check.Bytes(original.Raw119.AsSpan(60, 9).ToArray(), saved.Raw119.AsSpan(60, 9).ToArray());
            Check.True(saved.Attributes is { Reinforcement: 10, AmplificationType: 2,
                AmplificationValue: 37, Enchantment: 3601, EnchantUpgradeCount: 2 });
            Check.Equal((byte)2, saved.Raw119[18]);
            Check.True(!LocalItemRules.All(f.Assets).Any(i => i.InstanceId == original.InstanceId));
        }
        else Check.True(LocalItemRules.Same(original, Item(upgrade.Donor.TemplateId)));
    }
}

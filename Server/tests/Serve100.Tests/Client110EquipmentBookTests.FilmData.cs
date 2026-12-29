using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EquipmentBookTests
{
    private static Task FilmData(byte group)
    {
        bool weapon = group == 7;
        uint targetId = weapon ? 101001101u : group == 2 ? 100322715u : 100051198u;
        uint sourceId = weapon ? 101001067u : group == 2 ? 100322826u : 100230903u;
        byte level = group == 2 ? (byte)100 : (byte)105;
        ushort slot = weapon ? (ushort)12 : group == 2 ? (ushort)21 : (ushort)14;
        var kind = weapon ? LocalItemKind.Weapon : LocalItemKind.Equipment;
        var catalog = new FakeGrowthCatalog();
        var account = ReadyAccount();
        var target = MakeEquip(targetId, 0, 9, kind, slot, level, reinforce: 11);
        target = LocalEquipmentCraftRules.WithAttributes(target, target.Attributes with { Enchantment = 160011 });
        var donor = MakeEquip(sourceId, 0, 10, kind, slot, level);
        if (weapon)
            donor = donor with { Raw119 = donor.Raw119.SetItem(114, 15).SetItem(115, 42).SetItem(116, 120) };
        if (group == 2)
            donor = donor with { Raw119 = donor.Raw119.SetItem(114, 1).SetItem(118, 3) };
        catalog.Templates[sourceId] = donor.Template;
        catalog.FusionRecipes[sourceId] = new(group, sourceId, level, 110, [4], true, weapon, false, 20,
            [new Client110MaterialRequirement(10309021, 10)], 0, []);
        var attach = new LocalClient110FusionCommand(1, 9, targetId, 0, 10, sourceId, 0, -1, 0);
        var detach = new LocalClient110SeparationCommand(2, 9, targetId, 0, 0);
        LocalAssetsSnapshot Fuse(LocalItemAsset receiver, LocalItemAsset material)
        {
            var before = MakeAssets(account, 20, receiver, material, MakeStack(10309021, 121, 10));
            LocalAssetsRules.Validate(before, account);
            var plan = BookPlan(account, before, attach, catalog);
            LocalClient110GrowthRules.ValidatePlan(account, before, plan);
            return plan.Assets;
        }

        foreach (var bad in new[]
        {
            donor with { Detail = [1, 2, 3] },
            donor with { Attributes = donor.Attributes with { Epic110Options = new(1075) } },
            LocalEquipmentCraftRules.WithAttributes(donor, donor.Attributes with { Reinforcement = 11 }),
            LocalEquipmentCraftRules.WithAttributes(donor, donor.Attributes with { Forge = 2 }),
            LocalEquipmentCraftRules.WithAttributes(donor, donor.Attributes with { AmplificationType = 1, AmplificationValue = 25 }),
            LocalEquipmentCraftRules.WithAttributes(donor, donor.Attributes with { Enchantment = 160011 }),
            donor with { Raw119 = donor.Raw119.SetItem(14, 1) }
        })
            Check.Throws<InvalidDataException>(() => Fuse(target, bad));
        Check.Throws<InvalidDataException>(() => Fuse(target with { Raw119 = target.Raw119.SetItem(117, 88) }, donor));

        var fused = Fuse(target, donor);
        var marked = LocalItemRules.All(fused).Single();
        Check.Equal(0L, fused.Gold);
        Check.Bytes(donor.Raw119.AsSpan(114, 5).ToArray(), marked.Raw119.AsSpan(114, 5).ToArray());
        if (group != 2)
        {
            int offset = weapon ? 117 : 114;
            Check.Throws<InvalidDataException>(() => Fuse(target, donor with { Raw119 = donor.Raw119.SetItem(offset, 8) }));
            var saved = LocalItemRules.WithItems(fused, [marked with { Raw119 = marked.Raw119.SetItem(offset, 8) }]);
            LocalAssetsRules.Validate(saved, account);
            Check.Throws<InvalidDataException>(() => BookPlan(account, saved, detach, catalog));
            Check.Equal((byte)8, LocalItemRules.All(saved).Single().Raw119[offset]);
        }
        var separated = BookPlan(account, fused, detach, catalog);
        LocalClient110GrowthRules.ValidatePlan(account, fused, separated);
        var rows = LocalItemRules.All(separated.Assets);
        var restored = rows.Single(r => r.InstanceId == target.InstanceId);
        var returned = rows.Single(r => r.Template.TemplateId == sourceId);
        Check.Bytes(target.Raw119.ToArray(), restored.Raw119.ToArray());
        Check.Equal((byte)11, restored.Attributes.Reinforcement);
        Check.Equal(160011u, restored.Attributes.Enchantment);
        Check.Bytes(donor.Raw119.AsSpan(114, 5).ToArray(), returned.Raw119.AsSpan(114, 5).ToArray());
        return Task.CompletedTask;
    }

    private static Task FilmSockets(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new Client110GrowthCatalog(provider, items);
        var sockets = new LocalEmblemSocketCatalog(provider);
        var account = ReadyAccount();
        var device = LocalGiftBoxRules.Grant(items.Get(LocalEquipmentSocketRules.MaterialTemplate)!, 1, OzmaGrantTime);
        var seed = LocalAssetMutations.PlanChange(account, MakeAssets(account, 0), [],
            OzmaLegacyInputs(catalog).Add(device), new());
        var before = LocalItemRules.WithItems(seed, seed.Items.Select(r => r with { InstanceId = Guid.NewGuid() }));
        var tool = before.Items.Single(r => r.Template.TemplateId == device.Template.TemplateId);
        var attach = AttachOzma(before);
        foreach (uint id in new[] { OzmaShoulder, OzmaReceiver })
        {
            var selected = before.Items.Single(i => i.Template.TemplateId == id);
            var open = LocalEquipmentSocketRules.Plan(account, before, new(1, selected.Slot, id, tool.Slot),
                sockets, OzmaGrantTime.ToUnixTimeSeconds());
            LocalEquipmentSocketRules.ValidatePlan(account, before, open);
            var opened = open.Assets.Items.Single(r => r.InstanceId == selected.InstanceId);
            Check.True(LocalEquipmentSocketRules.ValidateSavedSockets(opened, sockets));
            if (id == OzmaShoulder)
            {
                Check.Throws<InvalidDataException>(() => BookPlan(account, open.Assets, attach, catalog));
                var filled = opened with { Raw119 = opened.Raw119.SetItem(LocalEquipmentEmblemRules.FirstEmblemOffset, 1) };
                var opaque = LocalItemRules.WithItems(open.Assets, open.Assets.Items.Select(r => r == opened ? filled : r));
                Check.Throws<InvalidDataException>(() => BookPlan(account, opaque, attach, catalog));
                continue;
            }
            var fused = BookPlan(account, open.Assets, attach, catalog);
            var detach = new LocalClient110SeparationCommand(3, selected.Slot, id, 0, 0);
            var after = BookPlan(account, fused.Assets, detach, catalog);
            LocalClient110GrowthRules.ValidatePlan(account, fused.Assets, after);
            var retained = after.Assets.Items.Single(i => i.InstanceId == selected.InstanceId);
            Check.Bytes(opened.Raw119.ToArray(), retained.Raw119.ToArray());
        }
        return Task.CompletedTask;
    }

    internal static async Task FilmDataStorage(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new Client110GrowthCatalog(provider, new LocalPvfItemTemplates(provider));
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Save(f.Account.Selected! with { Level = 110 });
        var grants = OzmaLegacyInputs(catalog);
        var grant = grants.Single(i => i.Template.TemplateId == OzmaShoulder);
        var invested = grant with { Attributes = grant.Attributes with { Reinforcement = 11 },
            Raw119 = grant.Raw119.SetItem(10, 11) };
        var seed = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], grants.Add(invested), new());
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seed, default))
            write.Commit();

        var executor = new LocalClient110GrowthExecutor(f.AssetsStore, catalog, new SeedOnlyExecutor(),
            () => OzmaGrantTime.ToUnixTimeSeconds(), () => 2);
        await using var session = new GameSession(16, executor);
        await f.Reconnect(session.Id);
        await session.SubmitAsync(new MistSeedCommand([f.Account, f.Assets]));
        var target = f.Assets.Items.Single(i => i.Template.TemplateId == OzmaReceiver);
        var protectedFilm = f.Assets.Items.Single(i => i.Template.TemplateId == OzmaShoulder && i.Attributes.Reinforcement == 11);
        var plain = f.Assets.Items.Single(i => i.Template.TemplateId == OzmaShoulder && i.Attributes.Reinforcement == 0);
        var sent = new List<WirePacket>();
        var handler = Client110GrowthModule.BuildCommandHandlers()[1738];
        async Task Send(ushort seq, LocalItemAsset donor, bool success)
        {
            sent.Clear();
            var body = new PacketWriter(19).U16(target.Slot).U32(OzmaReceiver).U8(0)
                .U16(donor.Slot).U32(OzmaShoulder).U8(0).I32(-1).U8(0).Bytes();
            await handler.HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer, 1, 1738, seq, false, body, body),
                GrowthContext(session, sent) with { NativeRequestIsNew = true }, default);
            var ack = sent.Single(p => p.Class == 1 && p.Opcode == 1738);
            Check.Equal(seq, ack.Sequence);
            Check.Equal(success ? 9 : 4, ack.Body.Length);
            Check.Equal(success ? (byte)1 : (byte)0, ack.Body[0]);
            if (!success) Check.Equal(1, sent.Count);
            f.Sync(session);
        }
        string before = await f.ReadFactsAsync();
        await Send(1, protectedFilm, false);
        Check.Equal(before, await f.ReadFactsAsync());
        await Send(2, plain, true);
        await f.Reconnect(Guid.NewGuid());
        Check.True(LocalItemRules.Same(protectedFilm, f.Assets.Items.Single(r => r.InstanceId == protectedFilm.InstanceId)));
        Check.True(!f.Assets.Items.Any(i => i.InstanceId == plain.InstanceId));
        Check.Equal(50u, f.Assets.Items.Single(i => i.Template.TemplateId == 10312876).Count);
        Check.Equal(10u, f.Assets.Items.Single(i => i.Template.TemplateId == 10309021).Count);
        Check.Equal(OzmaShoulder, f.Assets.Items.Single(i => i.InstanceId == target.InstanceId).Attributes.Amalgamation!.SourceTemplateId);
    }
}

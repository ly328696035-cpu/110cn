using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

public static partial class Client110EquipmentBookTests
{
    private const uint OzmaShoulder = 400150171;
    private const uint OzmaReceiver = 100150763;
    private static readonly DateTimeOffset OzmaGrantTime = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);

    private static ImmutableArray<LocalAssetGrant> OzmaLegacyInputs(Client110GrowthCatalog catalog)
    {
        var saved = catalog.PrepareEquipmentTemplate(OzmaShoulder)! with { OzmaFilmVariants = null };
        return [
            LocalGiftBoxRules.Grant(catalog.PrepareEquipmentTemplate(OzmaReceiver)!, 1, OzmaGrantTime, 9876),
            LocalGiftBoxRules.Grant(saved, 1, OzmaGrantTime, 12346),
            LocalGiftBoxRules.Grant(catalog.PrepareStackableTemplate(10312876)!, 100, OzmaGrantTime),
            LocalGiftBoxRules.Grant(catalog.PrepareStackableTemplate(10309021)!, 20, OzmaGrantTime)
        ];
    }

    private static LocalClient110FusionCommand AttachOzma(LocalAssetsSnapshot assets)
        => new(1, assets.Items.Single(i => i.Template.TemplateId == OzmaReceiver).Slot, OzmaReceiver, 0,
            assets.Items.Single(i => i.Template.TemplateId == OzmaShoulder).Slot, OzmaShoulder, 0, -1, 0);

    private static Task OzmaBookOptions(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new Client110GrowthCatalog(provider, new LocalPvfItemTemplates(provider));
        var account = ReadyAccount();
        var initial = LocalAssetMutations.PlanChange(account, MakeAssets(account, 0), [], OzmaLegacyInputs(catalog), new());
        var before = LocalItemRules.WithItems(initial, initial.Items.Select(i => i with { InstanceId = Guid.NewGuid() }));
        var material = before.Items.Single(i => i.Template.TemplateId == OzmaShoulder);
        var target = before.Items.Single(i => i.Template.TemplateId == OzmaReceiver);
        var command = AttachOzma(before);
        var detach = new LocalClient110SeparationCommand(2, target.Slot, OzmaReceiver, 0, 0);
        Check.True(material.Template.OzmaFilmVariants is null && material.Raw119[114] == 0);
        LocalAssetsSnapshot Replace(LocalAssetsSnapshot assets, LocalItemAsset item)
            => LocalItemRules.WithItems(assets, assets.Items.Select(r => r.InstanceId == item.InstanceId ? item : r));
        LocalAssetsSnapshot Fuse(LocalItemAsset donor)
        {
            var source = Replace(before, donor);
            var plan = BookPlan(account, source, command, catalog);
            LocalClient110GrowthRules.ValidatePlan(account, source, plan);
            return plan.Assets;
        }
        LocalItemAsset Separate(LocalAssetsSnapshot frozen, int seed)
        {
            var plan = LocalClient110GrowthRules.Plan(account, frozen, detach, catalog, OzmaGrantTime.ToUnixTimeSeconds(), seed);
            LocalClient110GrowthRules.ValidatePlan(account, frozen, plan);
            var clean = plan.Assets.Items.Single(i => i.InstanceId == target.InstanceId);
            Check.Bytes(target.Raw119.ToArray(), clean.Raw119.ToArray());
            Check.True(clean.Attributes.Amalgamation is null);
            var returned = plan.Assets.Items.Single(i => i.Template.TemplateId == OzmaShoulder);
            Check.True(LocalItemRules.OrdinaryNew(returned));
            Check.True(returned.Template.OzmaFilmVariants is { First: 1, Second: 2, Third: 3 });
            return returned;
        }
        foreach (byte choice in new byte[] { 0, 1, 2, 3 })
        {
            byte expected = choice == 0 ? (byte)2 : choice;
            var fused = Fuse(material with { Raw119 = material.Raw119.SetItem(114, choice) });
            var result = fused.Items.Single(i => i.InstanceId == target.InstanceId);
            Check.Bytes([expected, 0, 0, 0, 0], result.Raw119.AsSpan(114, 5).ToArray());
            Check.Equal(expected, Separate(fused, 2).Raw119[114]);
        }

        var attached = Fuse(material);
        var item = attached.Items.Single(i => i.InstanceId == target.InstanceId);
        var old = Replace(attached, item with { Raw119 = item.Raw119.SetItem(114, 0) });
        var restored = Separate(old, 1);
        Check.True(restored.Raw119[114] is 1 or 2 or 3);
        Check.Equal(restored.Raw119[114], Separate(old, 2).Raw119[114]);
        Check.Equal((byte)0, old.Items.Single(i => i.InstanceId == target.InstanceId).Raw119[114]);

        foreach (var invalid in new[]
        {
            material with { Template = material.Template with { ResourceHash = HashA } },
            material with { Template = material.Template with { OzmaFilmVariants = new(1, 2, 4) } },
            material with { Raw119 = material.Raw119.SetItem(114, 224) },
            material with { Raw119 = material.Raw119.SetItem(118, 7) }
        })
            Check.Throws<InvalidDataException>(() => Fuse(invalid));

        foreach (int offset in new[] { 114, 115, 118 })
        {
            var invalid = Replace(attached, item with { Raw119 = item.Raw119.SetItem(offset, 224) });
            Check.Throws<InvalidDataException>(() => Separate(invalid, 2));
        }
        Check.Throws<InvalidDataException>(() => BookPlan(account,
            Replace(before, target with { Raw119 = target.Raw119.SetItem(118, 9) }), command, catalog));
        Check.Equal((byte)0, material.Raw119[114]);
        return Task.CompletedTask;
    }

    internal static async Task OzmaBookStorage(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new Client110GrowthCatalog(provider, new LocalPvfItemTemplates(provider));
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Save(f.Account.Selected! with { Level = 110 });
        var seed = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], OzmaLegacyInputs(catalog), new());
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seed, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        var executor = new LocalClient110GrowthExecutor(f.AssetsStore, catalog, new SeedOnlyExecutor(),
            () => OzmaGrantTime.ToUnixTimeSeconds(), () => 2);
        LocalItemAsset Row(uint id) => f.Assets.Items.Single(r => r.Template.TemplateId == id);
        async Task Execute(SessionCommand command, bool cancel = false)
        {
            var result = await executor.ExecuteAsync(command, f.Context(), default);
            using var write = result.Prepared;
            Check.True(write is not null, (result.Outcome as LocalClient110GrowthOutcome)?.Reason ?? "Missing film write");
            if (cancel) return;
            var success = (LocalClient110GrowthOutcome)(write!.Commit() ?? write.Success).Outcome!;
            Check.Equal(LocalClient110GrowthStatus.Succeeded, success.StatusKind);
            f.Account = success.Account;
            f.Assets = success.Assets!;
        }

        await f.Reconnect(Guid.NewGuid());
        var target = Row(OzmaReceiver);
        var original = Row(OzmaShoulder);
        Check.Equal((byte)0, original.Raw119[114]);
        string saved = await f.ReadFactsAsync();
        var fuse = AttachOzma(f.Assets);
        await Execute(fuse, cancel: true);
        Check.Equal(saved, await f.ReadFactsAsync());
        await Execute(fuse);
        await f.Reconnect(Guid.NewGuid());
        Check.Equal((byte)2, Row(OzmaReceiver).Raw119[114]);
        Check.Equal(50u, Row(10312876).Count);
        Check.Equal(10u, Row(10309021).Count);
        Check.True(!f.Assets.Items.Any(r => r.InstanceId == original.InstanceId));

        var detach = new LocalClient110SeparationCommand(2, target.Slot, OzmaReceiver, 0, 0);
        string fused = await f.ReadFactsAsync();
        var unregistered = new FakeGrowthCatalog();
        unregistered.Templates[OzmaShoulder] = catalog.PrepareEquipmentTemplate(OzmaShoulder)!;
        var unavailable = new LocalClient110GrowthExecutor(f.AssetsStore, unregistered, new SeedOnlyExecutor(),
            () => OzmaGrantTime.ToUnixTimeSeconds(), () => 2);
        var rejected = await unavailable.ExecuteAsync(detach, f.Context(), default);
        Check.True(rejected.Prepared is null && rejected.Outcome is LocalClient110GrowthOutcome { StatusKind: LocalClient110GrowthStatus.Rejected });
        Check.Equal(fused, await f.ReadFactsAsync());
        await Execute(detach, cancel: true);
        Check.Equal(fused, await f.ReadFactsAsync());
        await Execute(detach);
        await f.Reconnect(Guid.NewGuid());
        var returned = Row(OzmaShoulder);
        Check.True(returned.InstanceId != original.InstanceId && returned.Template.OzmaFilmVariants?.Contains(2) == true);
        Check.Equal((byte)2, returned.Raw119[114]);
        Check.Equal((byte)0, Row(OzmaReceiver).Raw119[114]);
        Check.Equal(target.InstanceId, Row(OzmaReceiver).InstanceId);
        await Execute(AttachOzma(f.Assets));
        await f.Reconnect(Guid.NewGuid());
        Check.Equal((byte)2, Row(OzmaReceiver).Raw119[114]);
        Check.Equal(OzmaShoulder, Row(OzmaReceiver).Attributes.Amalgamation!.SourceTemplateId);
        Check.True(!f.Assets.Items.Any(i => i.Template.TemplateId is OzmaShoulder or 10312876 or 10309021));
    }
}

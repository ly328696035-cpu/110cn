using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

public static partial class Client110EquipmentCraftTests
{
    private static LocalItemAsset WithLukeSocket(LocalItemAsset donor, int emblem, int inactiveLane = 0)
    {
        var raw = donor.Raw119.ToArray();
        raw[60] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(61), emblem);
        BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(65), inactiveLane);
        return donor with { Raw119 = raw.ToImmutableArray() };
    }

    private static Task LukeEquipmentRecipes(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var emblems = new LocalEmblemSocketCatalog(provider);
        var craft = new LocalEquipmentCraftCatalog(provider) { InheritanceEmblems = emblems };
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), craft);
        var account = ReadyAccount();
        var now = DateTimeOffset.UtcNow;
        foreach (var (id, slot) in new (uint, ushort)[] { (10304471, 22), (10304472, 23), (10304473, 25) })
        {
            var recipe = catalog.ReadRecipe(id);
            var upgrade = recipe.Upgrade!;
            Check.True(recipe is { MinimumLevel: 90, SuccessRate: 10000, FailureMaterial: null, Chance: null, ProductCount: 1 });
            Check.True(upgrade.MaintainedSockets == emblems);
            Check.Equal(slot, upgrade.Donor.WornSlot);
            Check.Equal(slot, recipe.Product.WornSlot);
            Check.True(recipe.Materials.SequenceEqual([(10159623u, 40u), (10158964u, 5u), (3262u, 100u)]));
            var design = MakeStack(id, 65, 1) with { Template = items.Get(id)! };
            var original = RecipeBaseDonor(upgrade.Donor, 2);
            var inputs = recipe.Materials.Select((material, index) =>
            {
                var template = items.Get(material.TemplateId)!;
                ushort bagSlot = LocalSharedMaterialRules.TrySlot(material.TemplateId, out var shared)
                    ? shared : checked((ushort)(template.FirstBagSlot + index));
                return MakeStack(material.TemplateId, bagSlot, material.Count) with { Template = template };
            }).ToArray();
            LocalAssetsSnapshot Before(LocalItemAsset item) => MakeAssets(account, 0, [design, item, .. inputs]);
            LocalClient110RecipeCommand Command(LocalItemAsset item) => new(41, design.Slot, 1, design, recipe, 672) { Donor = item };
            LocalClient110WorkshopChange Apply(LocalAssetsSnapshot assets, LocalClient110RecipeCommand command) =>
                LocalClient110RecipeEnchantExecutor.PlanRecipe(account, assets, command, now);
            void Verify(LocalItemAsset donor)
            {
                var before = Before(donor);
                var request = Command(donor);
                var change = Apply(before, request);
                Check.Equal(5, change.Debits.Length);
                var product = LocalItemRules.All(change.Assets).Single();
                Check.Equal(recipe.Product, product.Template);
                Check.Equal(donor.Attributes with { QualitySeed = 672 }, product.Attributes);
                Check.Bytes(donor.Raw119.AsSpan(60, 9).ToArray(), product.Raw119.AsSpan(60, 9).ToArray());
                var plan = new LocalClient110WorkshopPlan(request, change.Assets, now, null);
                LocalClient110RecipeEnchantExecutor.ValidatePlan(account, before, plan);
                LocalAssetsRules.ValidateGameplayPlan(account, before, account.Selected!,
                    LocalClient110RecipeEnchantExecutor.RestoreEnchantTarget(before, change.Assets, plan));
                var altered = LocalItemRules.WithItems(change.Assets, [product with { Raw119 = product.Raw119.SetItem(60, 2) }]);
                Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.ValidatePlan(
                    account, before, plan with { Assets = altered }));
            }
            void Reject(LocalItemAsset item) =>
                Check.Throws<InvalidDataException>(() => Apply(Before(item), Command(item)));

            Verify(original);
            if (slot == 25)
            {
                Check.True(emblems.EquipmentSocketTypes(slot).IsEmpty);
                Reject(WithLukeSocket(original, -1));
                Reject(WithLukeSocket(original, 10001269));
            }
            else
            {
                Verify(WithLukeSocket(original, -1));
                Verify(WithLukeSocket(original, 10001269, -1));
                Reject(WithLukeSocket(original, 2550000));
                Reject(WithLukeSocket(original, 10001269, 10001269));
                Check.Throws<InvalidDataException>(() => Apply(Before(WithLukeSocket(original, 10001269)), Command(original)));
            }
            Reject(original with { Attributes = original.Attributes with { Locked = true } });
            Reject(original with { Attributes = original.Attributes with { Binding = 1 }, Raw119 = original.Raw119.SetItem(13, 1) });
            Reject(original with { Raw119 = original.Raw119.SetItem(103, 1) });
            Reject(original with { Detail = [1] });
            var duplicate = original with { InstanceId = Guid.NewGuid(), Slot = 10, Attributes = original.Attributes with { Locked = true } };
            Check.Throws<InvalidDataException>(() => Apply(MakeAssets(account, 0, [design, original, duplicate, .. inputs]), Command(original)));
            Check.Throws<InvalidDataException>(() => Apply(MakeAssets(account, 0, [design, original, .. inputs[..2]]), Command(original)));
            Check.Throws<InvalidDataException>(() => Apply(Before(original), Command(original) with { Draw = 0 }));
        }
        return Task.CompletedTask;
    }
}

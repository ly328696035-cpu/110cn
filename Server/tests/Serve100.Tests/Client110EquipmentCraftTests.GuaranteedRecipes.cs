using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

public static partial class Client110EquipmentCraftTests
{
    private static Task GuaranteedWeaponRecipes(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), new(provider));
        var account = ReadyAccount();
        var now = DateTimeOffset.UtcNow;
        uint[] soul = [.. Enumerable.Range(10303582, 35).Select(x => (uint)x), 10304074, 10304076];
        uint[] savior = [.. Enumerable.Range(10159666, 31).Select(x => (uint)x), 10300927, 10300928, 10303385,
            10303405, 10303659, 10303731, 10340732, 10341710];
        var outputs = new HashSet<uint>();
        foreach (uint id in soul.Concat(savior))
        {
            var recipe = catalog.ReadRecipe(id);
            bool isSoul = soul.Contains(id);
            Check.Equal(isSoul ? 84 : 90, recipe.MinimumLevel);
            Check.True(recipe is { SuccessRate: 10000, ProductCount: 1, FailureMaterial: null, Chance: null,
                WeaponUpgrade: not null, Product: { Kind: LocalItemKind.Weapon, InitialSealed: false, TradePolicy: null } });
            Check.True(outputs.Add(recipe.ProductId));
            (uint, uint)[] materials = isSoul ? [(10000204, 40), (3167, 250), (3037, 3000)]
                : [(10158964, 10), (10159623, 40), (10157918, 10)];
            Check.True(recipe.Materials.SequenceEqual(materials));
            var source = MakeStack(id, 65, 1) with { Template = items.Get(id)! };
            var original = RecipeBaseWeapon(recipe.WeaponUpgrade!.Weapon, 2);
            var input = recipe.Materials.Select((mat, n) =>
            {
                var template = items.Get(mat.TemplateId)!;
                ushort slot = LocalSharedMaterialRules.TrySlot(mat.TemplateId, out var shared)
                    ? shared : checked((ushort)(template.FirstBagSlot + n));
                return MakeStack(mat.TemplateId, slot, mat.Count) with { Template = template };
            }).ToArray();
            var bag = MakeAssets(account, 0, [source, original, .. input]);
            var command = new LocalClient110RecipeCommand(1, 65, 1, source, recipe, 689) { Weapon = original };
            LocalClient110WorkshopChange Make(LocalAssetsSnapshot assets, LocalClient110RecipeCommand request) =>
                LocalClient110RecipeEnchantExecutor.PlanRecipe(account, assets, request, now);
            var plan = Make(bag, command);
            Check.Equal(5, plan.Debits.Length);
            var created = LocalItemRules.All(plan.Assets).Single();
            Check.Equal(recipe.ProductId, created.Template.TemplateId);
            Check.Equal(original.Attributes with { QualitySeed = 689, Durability = recipe.Product.MaximumDurability },
                created.Attributes);
            Check.True(LocalItemTradeRules.MatchesEquipmentCore(created));
            Check.Throws<InvalidDataException>(() => Make(bag, command with { Draw = 0 }));
            Check.Throws<InvalidDataException>(() => Make(MakeAssets(account, 0, [source, original, .. input,
                original with { Slot = 10, InstanceId = Guid.NewGuid() }]), command));
            var socket = original with { Raw119 = original.Raw119.SetItem(LocalEquipmentSocketRules.BlockOffset, 1) };
            Check.Throws<InvalidDataException>(() => Make(MakeAssets(account, 0, [source, socket, .. input]),
                command with { Weapon = socket }));
        }
        Check.Equal(76, outputs.Count);
        return Task.CompletedTask;
    }
}

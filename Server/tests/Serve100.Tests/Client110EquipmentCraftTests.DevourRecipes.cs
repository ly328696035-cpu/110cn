using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EquipmentCraftTests
{
    private static Task DevourWeaponRecipes(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), new(provider));
        var growth = new Client110GrowthCatalog(provider, items);
        var account = ReadyAccount();
        var now = DateTimeOffset.UtcNow;
        // Each family has four fixed options. Experience 3 is level 1 on the 105 equipment curve.
        (LocalEpic110OptionState Options, (uint Design, uint Base, uint Output)[] Recipes)[] families =
        [
            (new(3, 505, 506, 40012, 40022),
                [(10332772, 101001047, 101001027),
                 (10332773, 101031089, 101031070),
                 (10332774, 101011221, 101011203),
                 (10332775, 101020981, 101020959),
                 (10332776, 101040746, 101040738)]),
            (new(3, 509, 510, 40003, 40023),
                [(10332777, 102000804, 102000791),
                 (10332778, 102020751, 102020738),
                 (10332779, 102040789, 102040775),
                 (10332780, 102010852, 102010839),
                 (10332781, 102030723, 102030716)]),
            (new(3, 513, 514, 40005, 40020),
                [(10332782, 104000827, 104000813),
                 (10332783, 104010809, 104010792),
                 (10332784, 104040814, 104040799),
                 (10332785, 104020785, 104020770),
                 (10332786, 104030815, 104030801)]),
            (new(3, 517, 518, 40001, 40013),
                [(10332787, 106000781, 106000765),
                 (10332788, 106020845, 106020829),
                 (10332789, 106010798, 106010781),
                 (10332790, 106030878, 106030862),
                 (10332791, 106040748, 106040741)]),
            (new(3, 521, 522, 40010, 40024),
                [(10332792, 108000769, 108000756),
                 (10332793, 108010751, 108010737),
                 (10332794, 108020654, 108020640),
                 (10332795, 108040729, 108040716),
                 (10332796, 108030778, 108030765)]),
            (new(3, 525, 526, 40002, 40014),
                [(10332797, 109000725, 109000716),
                 (10332798, 109010671, 109010660),
                 (10332799, 109030647, 109030637),
                 (10332800, 109040498, 109040491)]),
            (new(3, 529, 530, 40006, 40021),
                [(10332801, 114000423, 114000413),
                 (10332802, 114010403, 114010393),
                 (10332803, 114030295, 114030284),
                 (10332804, 114020294, 114020284)]),
            (new(3, 533, 534, 40004, 40011),
                [(10332805, 116010288, 116010278),
                 (10332806, 116020290, 116020280),
                 (10332807, 116030325, 116030315),
                 (10332808, 116000313, 116000303)]),
            (new(3, 1268, 1269, 40002, 40011),
                [(10340387, 117000142, 117000134),
                 (10341712, 117010149, 117010004)])
        ];
        var tested = new HashSet<uint>();
        foreach (var (options, recipes) in families)
        foreach (var (id, sourceId, outputId) in recipes)
        {
            Check.True(tested.Add(id));
            var recipe = catalog.ReadRecipe(id);
            var upgrade = recipe.WeaponUpgrade ?? throw new InvalidDataException($"Missing weapon recipe {id}");
            var rule = upgrade.Growth ?? throw new InvalidDataException($"Missing growth for C25 {id}");
            Check.Equal(105, recipe.MinimumLevel);
            Check.True(recipe.Materials.IsEmpty && recipe.FailureMaterial is null);
            Check.Equal(10000, recipe.SuccessRate);
            Check.Equal(1u, recipe.ProductCount);
            Check.Equal(sourceId, upgrade.Weapon.TemplateId);
            Check.Equal(outputId, recipe.Product.TemplateId);
            Check.Equal((byte)105, recipe.Product.MinimumLevel);
            Check.Equal(upgrade.Weapon.WeaponQualification, recipe.Product.WeaponQualification);
            Check.Equal(24048u, rule.GradeSeed);
            Check.Equal(options, rule.Options);
            Check.Equal(1, growth.LevelForExp(rule.Options.OptionExp));

            var map = MakeStack(id, 65, 1) with { Template = items.Get(id)! };
            var original = MakeEquip(sourceId, 0, 9, LocalItemKind.Weapon, 12, upgrade.Weapon.MinimumLevel)
                with { Template = upgrade.Weapon };
            // A legacy grant can have an unrelated stored seed. The source PVF always fixes its grade at 24048.
            var plain = new LocalItemAttributes(12345, upgrade.Weapon.MaximumDurability);
            var weapon = LocalEquipmentCraftRules.WithAttributes(original, plain);
            var before = MakeAssets(account, 0, map, weapon);
            var command = new LocalClient110RecipeCommand(1, map.Slot, 1, map, recipe, 98765) { Weapon = weapon };
            var plan = LocalClient110RecipeEnchantExecutor.PlanRecipe(account, before, command, now);
            Check.Equal(2, plan.Debits.Length);
            Check.Equal(0L, plan.Assets.Gold);
            var result = LocalItemRules.All(plan.Assets).Single();
            Check.Equal(outputId, result.Template.TemplateId);
            Check.Equal(24048u, result.Attributes.QualitySeed);
            Check.Equal(recipe.Product.MaximumDurability, result.Attributes.Durability);
            Check.Equal(options, result.Attributes.Epic110Options);
            Check.Equal(options, LocalClient110GrowthRules.ResolveEffectiveOptions(result, growth));
            var proof = new LocalClient110WorkshopPlan(command, plan.Assets, now, null);
            LocalClient110RecipeEnchantExecutor.ValidatePlan(account, before, proof);
            LocalAssetsRules.ValidateGameplayPlan(account, before, account.Selected!,
                LocalClient110RecipeEnchantExecutor.RestoreEnchantTarget(before, plan.Assets, proof));

            var wire = Client110AssetsPackets.ItemRow(LocalAssetsModule.ItemView(result));
            Check.Equal(188, wire.Length);
            Check.Equal(outputId, BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(2)));
            Check.Equal(24048u, BinaryPrimitives.ReadUInt32LittleEndian(wire.AsSpan(6)));
            for (int i = 0; i < 4; i++)
                Check.Equal(options.GetOption(i), BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(154 + i * 2)));
            Check.Equal(3UL, BinaryPrimitives.ReadUInt64LittleEndian(wire.AsSpan(167)));

            if (id != 10332772) continue;
            foreach (var invalid in new[]
            {
                plain with { Reinforcement = 1 }, plain with { Forge = 1 },
                plain with { AmplificationType = 2, AmplificationValue = 37 },
                plain with { Enchantment = 3601 }, plain with { Locked = true },
                plain with { Epic110Options = options }
            })
            {
                var altered = LocalEquipmentCraftRules.WithAttributes(weapon, invalid);
                var unsafeSource = MakeAssets(account, 0, map, altered);
                Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.PlanRecipe(
                    account, unsafeSource, command with { Weapon = altered }, now));
            }
            var two = MakeAssets(account, 0, map, weapon, weapon with { InstanceId = Guid.NewGuid(), Slot = 10 });
            Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.PlanRecipe(account, two, command, now));
            Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.PlanRecipe(
                account, MakeAssets(account, 0, map), command, now));
            var young = account.Selected! with { Level = 104 };
            Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.PlanRecipe(
                account with { Selected = young, Characters = [young] }, before, command, now));
            foreach (var modified in new[]
            {
                result.Attributes with { QualitySeed = 12345 },
                result.Attributes with { Epic110Options = null },
                result.Attributes with { Epic110Options = options with { OptionExp = growth.ExpForLevel(30) } },
                result.Attributes with { Epic110Options = families[1].Options }
            })
            {
                var forged = LocalItemRules.WithItems(plan.Assets, [result with { Attributes = modified }]);
                Check.Throws<InvalidDataException>(() => LocalClient110RecipeEnchantExecutor.ValidatePlan(account, before,
                    proof with { Assets = forged }));
            }
        }
        Check.Equal(39, tested.Count);
        return Task.CompletedTask;
    }
}

using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EquipmentBookTests
{
    private static IEnumerable<(string, Func<Task>)> GrowthSafetyCases()
    {
        yield return ("110CN B701 Seon fees skip a stack carrying an unsupported core", () => SeonMaterial(true));
        yield return ("110CN B701 Seon fees consume the first ordinary material stack", () => SeonMaterial(false));
        yield return ("110CN B702 carving rejects an ineligible donor rarity", () => CarveRarity(true));
        yield return ("110CN B702 carving accepts asymmetric source and target rarity lists", () => CarveRarity(false));
        yield return ("110CN B702 carving rejects an ineligible target rarity", () => CarveRarity(false, true));
        yield return ("110CN B703 Seon upgrade refuses a stale cross-part replacement", () => SeonMapping(true));
        yield return ("110CN B703 Seon upgrade retains the instance and reinforcement", () => SeonMapping(false));
        yield break;
    }

    private static LocalClient110GrowthPlan BookPlan(LocalAccountSnapshot account, LocalAssetsSnapshot before,
        SessionCommand command, ILocalClient110GrowthCatalog catalog)
        => LocalClient110GrowthRules.Plan(account, before, command, catalog, 1_700_000_000, 7);

    private static Task SeonMaterial(bool opaque)
    {
        var account = ReadyAccount();
        var item = MakeEquip(100051198, 0, 9, LocalItemKind.Equipment, 14, 105, epic110: new(2_808_799));
        var first = MakeStack(10327283, 121, 2);
        if (opaque) first = first with { Raw119 = first.Raw119.SetItem(90, 1) };
        var before = MakeAssets(account, 20, item, first, MakeStack(10327283, 122, 2));
        var catalog = new FakeGrowthCatalog();
        catalog.SeonUpgrades[100051198] = new(100051198, 100051204, 2_808_798, 20, [new(10327283, 2)]);
        catalog.Templates[100051204] = EquipTemplate(100051204, LocalItemKind.Equipment, 14, 110);
        var plan = BookPlan(account, before, new LocalClient110SeonUpgradeCommand(1, 0, 9), catalog);
        Check.Equal(0L, plan.Assets.Gold);
        Check.Equal(100051204u, plan.Result.ResultItemId);
        var saved = LocalItemRules.All(plan.Assets).Single(r => r.Template.Kind == LocalItemKind.Stackable);
        Check.Equal(opaque ? (ushort)121 : (ushort)122, saved.Slot);
        Check.Equal(2u, saved.Count);
        return Task.CompletedTask;
    }


    private static Task CarveRarity(bool invalidSource, bool invalidTarget = false)
    {
        var account = ReadyAccount();
        var before = MakeAssets(account, 25_000,
            MakeEquip(100050882, 0, 9, LocalItemKind.Equipment, 14, 100, reinforce: 11),
            MakeEquip(100051198, 0, 10, LocalItemKind.Equipment, 14, 105));
        var catalog = new FakeGrowthCatalog { CarvingRule = new(25_000, 0, 0, [(100, 100, 105, 105)], [3], [4]) };
        catalog.Rarities[100050882] = invalidSource ? 4 : 3;
        catalog.Rarities[100051198] = invalidTarget ? 3 : 4;
        var cmd = new LocalClient110CarvingOrFusionUpgradeCommand(1, 0, 9, 100050882, 10, 100051198, 1, 0, 0, 0, 0, 0, -1);
        if (invalidSource || invalidTarget) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, catalog));
        else
        {
            var after = BookPlan(account, before, cmd, catalog).Assets;
            Check.Equal(0L, after.Gold);
            Check.Equal((byte)11, after.Items.Single(r => r.Slot == 10).Attributes.Reinforcement);
        }
        return Task.CompletedTask;
    }


    private static Task SeonMapping(bool stale)
    {
        var account = ReadyAccount();
        var item = MakeEquip(100051198, 0, 9, LocalItemKind.Equipment, stale ? (ushort)15 : (ushort)14, 105,
            reinforce: 10, epic110: new(2_808_799));
        var before = MakeAssets(account, 20, item);
        var catalog = new FakeGrowthCatalog();
        catalog.SeonUpgrades[100051198] = new(100051198, 100051204, 2_808_798, 20, []);
        catalog.Templates[100051204] = EquipTemplate(100051204, LocalItemKind.Equipment, 14, 110);
        var cmd = new LocalClient110SeonUpgradeCommand(1, 0, 9);
        if (stale) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, catalog));
        else
        {
            var saved = BookPlan(account, before, cmd, catalog).Assets.Items.Single();
            Check.True(saved.InstanceId == item.InstanceId && saved.Attributes.Reinforcement == 10 && saved.Template.MinimumLevel == 110);
        }
        return Task.CompletedTask;
    }

}

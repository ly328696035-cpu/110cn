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

}

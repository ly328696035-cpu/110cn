using System.Collections.Immutable;
using System.Globalization;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed partial class LocalClient110WorkshopCatalog
{
    private enum ChanceKind { Soul, Aiolite, Gold, Ozma, Sirocco }

    // 这些设计图只消耗材料，不接受已有武器作为底材。30% 和 40% 共用成品，但失败返还量不同。
    private static (ChanceKind Kind, int Rate)? ChanceRecipe(uint id) => id switch
    {
        >= 10315113 and <= 10315125 => (ChanceKind.Soul, 1000),
        >= 10319562 and <= 10319567 => (ChanceKind.Aiolite, 1000),
        10319637 or >= 10319810 and <= 10319943 => (ChanceKind.Gold, 1000),
        >= 10325766 and <= 10325790 => (ChanceKind.Ozma, 3000),
        >= 490024643 and <= 490024667 => (ChanceKind.Ozma, 4000),
        >= 10325791 and <= 10325805 => (ChanceKind.Sirocco, 3000),
        >= 490024679 and <= 490024693 => (ChanceKind.Sirocco, 4000),
        _ => null
    };

    private LocalClient110RecipeDefinition ReadChanceRecipe(uint id, GiftResourceScript recipe, ChanceKind kind, int rate)
    {
        bool ozma = kind == ChanceKind.Ozma, raid = ozma || kind == ChanceKind.Sirocco;
        bool gold = kind == ChanceKind.Gold, randomRemodel = kind == ChanceKind.Soul;
        bool Has(string field) => recipe.Fields.Any(row => row.Name == field);
        if (recipe.Section("success rate") != rate.ToString(CultureInfo.InvariantCulture)
            || recipe.Section("minimum level") != "1" || recipe.Section("need material").Length != 0
            || recipe.Section("maintain ability") != (raid ? "`normal`" : "")
            || recipe.Section("attach type") != (ozma ? "" : raid ? "`[account]`" : "`[trade]`")
            || recipe.Section("trade limit") != (ozma ? "1 `[account]`" : "")
            || recipe.Section("bidding start price") != (raid ? "1000000" : "")
            || Has("max random option enchant") != ozma || recipe.Section("max random option enchant").Length != 0
            || Has("remodel random") != randomRemodel || recipe.Section("remodel random") != (randomRemodel ? "1" : ""))
            throw new InvalidDataException("Unrecognized chance recipe options");

        var input = ReadPairs(recipe.Section("input item"), leadingGold: gold);
        var failure = ReadPairs(recipe.Section("fail output"));
        var output = ReadPairs(recipe.Section("output item"));
        bool valid = kind switch
        {
            ChanceKind.Soul => input is [(10312876, 50), (10315126, 400), (3167, 104), (3262, 48), (10000224, 1)]
                && failure is [(10315126, 100)],
            ChanceKind.Aiolite => input is [(10312876, 95), (3167, 150), (3262, 50)] && failure.Length == 0,
            ChanceKind.Gold => input is [(0, 300000), (3167, 150), (3262, 50)] && failure.Length == 0
                && _texts.Resolve("stackable", 0) == "stackable/gold.stk",
            _ => input is [(10312876, 200), (_, 50), (3167, 300)]
                && input[1].Id == (ozma ? 490021192u : 10316031u)
                && failure is [_] && failure[0] == (input[1].Id, rate == 3000 ? 80u : 50u)
        };
        if (!valid || output is not [(_, 1)])
            throw new InvalidDataException("Unrecognized chance recipe materials or return");

        // 0 号为金币余额，不作为普通背包材料。失败返还的是已消耗材料中的一种。
        var materials = input.Skip(gold ? 1 : 0).ToImmutableArray();
        uint result = output[0].Id;
        templates.Prepare(materials.Select(row => row.Id).Append(result).Append(id));
        if (templates.Get(id) is not { Kind: LocalItemKind.Stackable, FirstBagSlot: 65 }
            || materials.Any(row => templates.Get(row.Id) is not { Kind: LocalItemKind.Stackable, FirstBagSlot: 121 })
            || templates.Get(result) is not { Kind: LocalItemKind.Equipment, AccountCommonInventory: false } product
            || LocalItemRules.BagLocation(product) != 0)
            throw new InvalidDataException("Chance recipe requires personal equipment and valid materials");
        var path = _texts.Resolve("equipment", result);
        var reward = new GiftResourceScript(_texts.Text(path));
        if (reward.Section("attach type") != (raid ? "`[trade]`" : "`[sealing]`")
            || reward.Section("minimum level") != "100" || reward.Section("rarity") != "4"
            || reward.Fields.Any(f => f.Name is "trade limit" or "trade limit max" or "trade only auction"
                or "usable period" or "expiration date" or "random option"))
            throw new InvalidDataException("Unsupported chance recipe equipment state");

        byte variant = 0;
        ImmutableArray<uint> weights = default;
        if (ozma)
            (product, variant) = (equipment ?? new LocalEquipmentCraftCatalog(_texts)).PrepareWorkshopOzmaFilm(product);
        else if (raid)
        {
            if (reward.Section("fix ability info list").Length == 0 || reward.Section("custom ability type").Length != 0)
                throw new InvalidDataException("Sirocco recipe requires fixed fusion attributes");
        }
        else
        {
            if (reward.Section("remodel equip") != "1" || reward.Section("remodel group") != (gold ? "2" : "1"))
                throw new InvalidDataException("Missing remodel equipment group");
            product = ReadSealedEquipment(result, path, LocalItemKind.Equipment);
            // [remodel count] 属于装备属性。只有图纸明确带 [remodel random] 时才随机生成改造等级。
            if (randomRemodel) weights = ReadRecipeRemodelWeights();
        }
        return new(id, 1, materials, product, 1)
        {
            Chance = new(rate, gold ? input[0].Count : 0, failure.Length == 0 ? null : templates.Get(failure[0].Id),
                failure.Length == 0 ? 0 : failure[0].Count, variant, weights)
        };
    }

    private ImmutableArray<uint> ReadRecipeRemodelWeights()
    {
        var parameters = new GiftResourceScript(_texts.Text("etc/(r)serverparameter.etc"));
        var rows = GiftResourceScript.Integers(parameters.Section("upgrade with compound remodel"));
        if (rows.Length != 12)
            throw new InvalidDataException("Expected remodel levels 0 through 5");
        var weights = ImmutableArray.CreateBuilder<uint>(6);
        for (int i = 0; i < rows.Length; i += 2)
        {
            if (rows[i] != weights.Count || rows[i + 1] == 0)
                throw new InvalidDataException("Invalid recipe remodel level or weight");
            weights.Add(rows[i + 1]);
        }
        if (weights.Sum(weight => (long)weight) != 1000)
            throw new InvalidDataException("Invalid recipe remodel weight total");
        return weights.MoveToImmutable();
    }
}

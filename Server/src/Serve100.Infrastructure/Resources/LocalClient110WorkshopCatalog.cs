using System.Collections.Immutable;
using System.Globalization;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed partial class LocalClient110WorkshopCatalog(PvfResourceProvider resources, LocalPvfItemTemplates templates,
    LocalExpertJobCatalog experts, LocalEquipmentCraftCatalog equipment, LocalCommerceCatalog? commerce = null)
{
    private readonly CommerceResourceTexts _texts = new(resources);
    private readonly ILocalLotteryCatalog _lottery = (ILocalLotteryCatalog?)commerce ?? new LocalPvfLotteryCatalog(resources);
    private const uint SeaTreasureMap = 7253;

    private static readonly HashSet<string> RecipeFields = new(StringComparer.Ordinal)
    {
        "name", "explain", "flavor text", "grade", "rarity", "usable job", "/usable job",
        "minimum level", "attach type", "weight", "price", "bidding start price", "value", "equipment physical attack",
        "icon", "icon marks", "/icon marks", "field image", "stackable type", "move wav",
        "string data", "/string data", "need material", "/need material", "input item", "/input item",
        "output item", "/output item", "need skill", "/need skill", "maintain ability", "broadcast type",
        "drop epic bim effect", "dont draw trade limit icon mark", "dont draw equipment grade desc",
        "quality", "cool time", "expiration date", "usable period", "item category", "/item category",
        "dont delete", "not deletable", "monster card id", "/monster card id"
    };

    public LocalClient110RecipeDefinition ReadRecipe(uint id)
    {
        var script = new GiftResourceScript(_texts.Text(_texts.Resolve("stackable", id)));
        var chance = ChanceRecipe(id);
        bool upgrade = chance is null && script.Fields.Any(field => field.Name == "success rate");
        if (script.Section("stackable type") != "`[recipe]` 1"
            || script.Section("usable job") != "`[all]`"
            || script.Section("need skill").Length != 0
            || script.Section("maintain ability") is not ("" or "`normal`")
            || !script.Fields.All(field => RecipeFields.Contains(field.Name) || id == SeaTreasureMap && field.Name == "stack limit"
                || (upgrade || chance is not null) && field.Name is "success rate" or "fail output" or "/fail output"
                || upgrade && field.Name is "purchase limit" or "/purchase limit"
                || chance is not null && field.Name is "trade limit" or "max random option enchant" or "remodel random"))
            throw new InvalidDataException("Unsupported ordinary recipe resource");
        if (chance is { } rule)
            return ReadChanceRecipe(id, script, rule.Kind, rule.Rate);
        // [need material] 是商店购买图纸时的成本，C25 只扣 [input item]。
        _ = ReadPairs(script.Section("need material"));
        var materials = ReadPairs(script.Section("input item"))
            .GroupBy(row => row.Id).Select(group => (group.Key, group.Aggregate(0u, (count, row) => checked(count + row.Count))))
            .ToImmutableArray();
        var output = ReadPairs(script.Section("output item"));
        if (materials.IsEmpty || output.Length != 1 || materials.Any(row => row.Key == id || row.Key == output[0].Id))
            throw new InvalidDataException("Recipe materials or deterministic output are unavailable");
        var product = output[0];
        templates.Prepare(materials.Select(row => row.Key).Append(product.Id));
        if (templates.Get(product.Id) is not { } template
            || template.Kind is not (LocalItemKind.Stackable or LocalItemKind.Equipment or LocalItemKind.Weapon)
            || template.AccountCommonInventory || LocalItemRules.BagLocation(template) != 0)
            throw new InvalidDataException("Recipe requires unsupported material or result state");
        var productPath = _texts.Resolve(template.Kind == LocalItemKind.Stackable ? "stackable" : "equipment", product.Id);
        var productScript = new GiftResourceScript(_texts.Text(productPath));
        // 藏宝图只有在同版开罐目录已能完整解析普通物品和宠物蛋时才允许制作。
        if (id == SeaTreasureMap && (!uint.TryParse(script.Section("stack limit"), NumberStyles.None, CultureInfo.InvariantCulture,
                out var limit) || limit == 0 || templates.Get(id)?.StackLimit != limit
            || product.Id != LocalLotteryRules.SeaJar || product.Count != 1
            || _lottery.FindLottery(product.Id)?.Gift is not { Client110Verified: true } jar
            || !LocalItemRules.SameBoxSourceTemplate(template, jar.Template)))
            throw new InvalidDataException("Sea treasure map requires a complete matching lottery");
        // 机械崛起自选礼盒图纸的起拍价只用于拍卖展示，不是制作费用，也不授予交易权限。
        if (script.Fields.Any(field => field.Name == "bidding start price")
            && (!uint.TryParse(script.Section("bidding start price"), NumberStyles.None, CultureInfo.InvariantCulture, out var price)
                || price == 0 || script.Section("attach type") != "`[account]`"
                || template.Kind != LocalItemKind.Stackable || product.Count != 1
                || productScript.Section("stackable type") != "`[booster selection]` 0"
                || productScript.Section("attach type") != "`[account]`"))
            throw new InvalidDataException("Unsupported auction metadata on ordinary recipe");
        if (template.TradePolicy is null && productScript.Fields.Any(field =>
                field.Name is "trade limit" or "trade limit max"
                || field.Name == "attach type" && field.Value is "`[trade limit]`" or "`[trade limit account]`"))
            throw new InvalidDataException("Recipe result finite trade policy is unavailable");
        string levelText = script.Section("minimum level");
        int level = levelText.Length == 0 ? 1 : int.Parse(levelText, CultureInfo.InvariantCulture);
        if (level is < 1 or > 255) throw new InvalidDataException("Recipe level is unsupported");
        LocalClient110WeaponUpgrade? weaponUpgrade = null;
        if (upgrade)
        {
            if (product.Count != 1 || template.Kind != LocalItemKind.Weapon || materials[0].Item2 != 1
                || templates.Get(materials[0].Key) is not { Kind: LocalItemKind.Weapon } weapon)
                throw new InvalidDataException("Recipe requires one weapon and one replacement weapon");
            weaponUpgrade = ReadWeaponUpgrade(script, weapon, productScript);
            materials = materials.RemoveAt(0);
            if (productScript.Section("attach type") == "`[sealing]`")
            {
                template = ReadSealedEquipment(product.Id, productPath, LocalItemKind.Weapon);
            }
        }
        if (materials.Any(row => templates.Get(row.Key) is not { Kind: LocalItemKind.Stackable }
            || row.Key == weaponUpgrade?.FailureMaterial?.TemplateId))
            throw new InvalidDataException("Recipe requires unsupported materials");
        return new(id, level, materials, template, product.Count) { WeaponUpgrade = weaponUpgrade };
    }

    private LocalItemTemplate ReadSealedEquipment(uint id, string path, LocalItemKind kind)
    {
        string text = _texts.Text(path);
        var tokens = LocalPvfItemTemplates.HasQualificationField(text) ? _texts.WeaponRequirementTokens(path) : null;
        var template = LocalPvfGiftItemTemplates.ParseGiftBoxAcquisition(id, true, text,
            _texts.Hash(path), tokens, isClient110: true);
        if (!template.InitialSealed || template.Kind != kind)
            throw new InvalidDataException("Recipe did not resolve a sealed equipment reward");
        return template;
    }

    private LocalClient110WeaponUpgrade ReadWeaponUpgrade(GiftResourceScript recipe, LocalItemTemplate weapon,
        GiftResourceScript product)
    {
        var original = new GiftResourceScript(_texts.Text(_texts.Resolve("equipment", weapon.TemplateId)));
        var failure = ReadPairs(recipe.Section("fail output"));
        int chance = recipe.Section("success rate") switch { "1000" => 1000, "10000" => 10000, _ => 0 };
        if (chance == 0 || recipe.Section("maintain ability") != "`normal`"
            || original.Section("equipment type") != product.Section("equipment type")
            || original.Section("attach type") != "`[trade]`"
            || product.Section("attach type") is not ("`[trade]`" or "`[sealing]`")
            || original.Fields.Concat(product.Fields).Any(f => f.Name is "trade limit" or "trade only auction" or "trade limit max"
                or "remodel group" or "random option" or "usable period" or "expiration date")
            || failure.Length > 2 || chance < 10000 && failure.Length == 0
            || failure.Length > 0 && failure[0] != (weapon.TemplateId, 1u))
            throw new InvalidDataException("Unsupported weapon recipe upgrade or failure return");
        LocalItemTemplate? material = null;
        if (failure.Length == 2)
        {
            if (failure[1] is not (10308622u or 10150748u, 1u)
                || (material = templates.Get(failure[1].Id)) is not { Kind: LocalItemKind.Stackable, FirstBagSlot: 121 })
                throw new InvalidDataException("Unknown weapon recipe failure material");
        }
        return new(weapon, chance, material);
    }

    public (LocalEquipmentEnchantDefinition Enchant, LocalEquipmentCraftEquipmentDefinition Equipment) ReadPortableEnchant(
        uint deviceId, uint cardId, uint targetId)
    {
        var script = new GiftResourceScript(_texts.Text(_texts.Resolve("stackable", deviceId)));
        if (script.Section("action type") != "`[portable enchant]` 0"
            || script.Section("stackable type") != "`[waste]` 0"
            || script.Section("action usable place") != "`[village]` `[seria room]` `[dont use assult]`")
            throw new InvalidDataException("Unsupported portable enchant device resource");
        var card = experts.FindCard(cardId) ?? throw new InvalidDataException("Portable enchant card resource is unavailable");
        equipment.Prepare([card.BeadId, targetId]);
        var enchant = equipment.FindEnchant(card.BeadId);
        var target = equipment.FindEquipment(targetId);
        if (enchant is null || target is null || enchant.CardTemplateId != cardId)
            throw new InvalidDataException("Portable enchant equipment or card rule is unavailable");
        return (enchant, target);
    }

    private static (uint Id, uint Count)[] ReadPairs(string value, bool leadingGold = false)
    {
        var fields = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length % 2 != 0) throw new InvalidDataException("Malformed recipe PVF rows");
        var rows = new (uint, uint)[fields.Length / 2];
        for (int i = 0; i < rows.Length; i++)
        {
            if (!uint.TryParse(fields[i * 2], NumberStyles.None, CultureInfo.InvariantCulture, out uint id)
                || id == 0 && !(leadingGold && i == 0)
                || !uint.TryParse(fields[i * 2 + 1], NumberStyles.None, CultureInfo.InvariantCulture, out uint count) || count == 0)
                throw new InvalidDataException("Invalid recipe PVF identity or count");
            rows[i] = (id, count);
        }
        return rows;
    }
}

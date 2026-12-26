using System.Collections.Immutable;
using System.Globalization;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed class LocalClient110WorkshopCatalog(PvfResourceProvider resources, LocalPvfItemTemplates templates,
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
        if (script.Section("stackable type") != "`[recipe]` 1"
            || script.Section("usable job") != "`[all]`"
            || script.Section("need skill").Length != 0
            || script.Section("maintain ability") is not ("" or "`normal`")
            || !script.Fields.All(field => RecipeFields.Contains(field.Name) || id == SeaTreasureMap && field.Name == "stack limit"))
            throw new InvalidDataException("Unsupported ordinary recipe resource");
        var materials = ReadPairs(script.Section("input item")).Concat(ReadPairs(script.Section("need material")))
            .GroupBy(row => row.Id).Select(group => (group.Key, group.Aggregate(0u, (count, row) => checked(count + row.Count))))
            .ToImmutableArray();
        var output = ReadPairs(script.Section("output item"));
        if (materials.IsEmpty || output.Length != 1 || materials.Any(row => row.Key == id || row.Key == output[0].Id))
            throw new InvalidDataException("Recipe materials or deterministic output are unavailable");
        var product = output[0];
        templates.Prepare(materials.Select(row => row.Key).Append(product.Id));
        if (materials.Any(row => templates.Get(row.Key) is not { Kind: LocalItemKind.Stackable })
            || templates.Get(product.Id) is not { } template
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
        return new(id, level, materials, template, product.Count);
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

    private static (uint Id, uint Count)[] ReadPairs(string value)
    {
        var fields = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length % 2 != 0) throw new InvalidDataException("Malformed recipe PVF rows");
        var rows = new (uint, uint)[fields.Length / 2];
        for (int i = 0; i < rows.Length; i++)
        {
            if (!uint.TryParse(fields[i * 2], NumberStyles.None, CultureInfo.InvariantCulture, out uint id) || id == 0
                || !uint.TryParse(fields[i * 2 + 1], NumberStyles.None, CultureInfo.InvariantCulture, out uint count) || count == 0)
                throw new InvalidDataException("Invalid recipe PVF identity or count");
            rows[i] = (id, count);
        }
        return rows;
    }
}

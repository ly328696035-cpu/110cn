using System.Collections.Immutable;
using System.Globalization;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed partial class LocalClient110WorkshopCatalog(PvfResourceProvider resources, LocalPvfItemTemplates templates,
    LocalExpertJobCatalog experts, LocalEquipmentCraftCatalog equipment, LocalCommerceCatalog? commerce = null,
    ILocalClient110GrowthCatalog? growth = null)
{
    private readonly CommerceResourceTexts _texts = new(resources);
    private readonly ILocalLotteryCatalog _lottery = (ILocalLotteryCatalog?)commerce ?? new LocalPvfLotteryCatalog(resources);
    private readonly Lazy<ILocalClient110GrowthCatalog> _growth = new(() => growth ?? new Client110GrowthCatalog(resources, templates));
    private const uint SeaTreasureMap = 7253;
    private const uint ScentBox = 490024601;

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
        // Guaranteed upgrades omit [success rate]. Each family has an explicit source and result contract.
        bool soul = id is >= 10303582 and <= 10303616 or 10304074 or 10304076;
        bool savior = id is >= 10159666 and <= 10159696 or 10300927 or 10300928 or 10303385 or 10303405
            or 10303659 or 10303731 or 10340732 or 10341710;
        bool luke = resources.BudgetPolicy.IsClient110 && LocalPvfGiftItemTemplates.IsLukeEquipmentRecipe(id, script);
        bool guaranteed = soul || savior || luke;
        bool upgrade = guaranteed || chance is null && script.Fields.Any(field => field.Name == "success rate");
        if (script.Section("stackable type") != "`[recipe]` 1"
            || script.Section("usable job") != "`[all]`"
            || script.Section("need skill").Length != 0
            || script.Section("maintain ability") is not ("" or "`normal`")
            || !script.Fields.All(field => RecipeFields.Contains(field.Name) || id == SeaTreasureMap && field.Name == "stack limit"
                || id == ScentBox && field is { Name: "hide booster info", Value: "1" }
                || (savior || luke) && field is { Name: "maintain socket stat", Value: "" }
                || (!guaranteed && upgrade || chance is not null) && field.Name is "success rate" or "fail output" or "/fail output"
                || upgrade && field.Name is "purchase limit" or "/purchase limit"
                || chance is not null && field.Name is "trade limit" or "max random option enchant" or "remodel random"))
            throw new InvalidDataException("Unsupported ordinary recipe resource");
        if (chance is { } rule)
            return ReadChanceRecipe(id, script, rule.Kind, rule.Rate);
        // [need material] 是商店购买图纸时的成本，C25 只扣 [input item]。
        _ = ReadPairs(script.Section("need material"));
        var input = ReadPairs(script.Section("input item"));
        var output = ReadPairs(script.Section("output item"));
        // [hide booster info] 只影响预览，宝匣仍由 C25 消耗，不另行开罐或抽取。
        if (id == ScentBox && (script.Section("hide booster info") != "1" || script.Section("attach type") != "`[trade]`"
            || script.Section("minimum level") != "1" || input is not [(10316031, 220)] || output is not [(10316033, 1)]))
            throw new InvalidDataException("Unrecognized Sirocco scent box");
        if (id is >= 10332772 and <= 10332808 or 10340387 or 10341712)
            return ReadGrowingWeapon(id, script, input, output);
        if (id is 10343729 or 10343730 or >= 10344011 and <= 10344036
            or >= 10344039 and <= 10344048 or >= 490031184 and <= 490031187)
            return ReadPetArtifactRecipe(id, script, input, output);
        var materials = input
            .GroupBy(row => row.Id).Select(group => (group.Key, group.Aggregate(0u, (count, row) => checked(count + row.Count))))
            .ToImmutableArray();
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
        LocalClient110EquipmentUpgrade? upgradeRule = null;
        if (luke)
        {
            var original = templates.Get(materials[0].Key);
            var donorScript = new GiftResourceScript(_texts.Text(_texts.Resolve("equipment", materials[0].Key)));
            if (level != 90 || script.Section("attach type") != "`[trade]`"
                || original is not { Kind: LocalItemKind.Equipment, WornSlotIsNative: true, WornSlot: 22 or 23 or 25,
                    MinimumLevel: 90, InitialSealed: false, TradePolicy: null }
                || template is not { Kind: LocalItemKind.Equipment, WornSlotIsNative: true,
                    MinimumLevel: 90, InitialSealed: false, TradePolicy: null }
                || original.WornSlot != template.WornSlot || donorScript.Section("rarity") != "6" || productScript.Section("rarity") != "4"
                || donorScript.Section("attach type") != "`[trade]`" || productScript.Section("attach type") != "`[trade]`")
                throw new InvalidDataException("Luke recipe requires the verified permanent same-part equipment");
            upgradeRule = new(original, 10000, null)
            {
                MaintainedSockets = equipment.InheritanceEmblems ?? new LocalEmblemSocketCatalog(resources)
            };
            materials = materials.RemoveAt(0);
        }
        else if (upgrade)
        {
            if (product.Count != 1 || template.Kind != LocalItemKind.Weapon || materials[0].Item2 != 1
                || templates.Get(materials[0].Key) is not { Kind: LocalItemKind.Weapon } weapon)
                throw new InvalidDataException("Recipe requires one weapon and one replacement weapon");
            if (guaranteed)
            {
                bool valid = soul
                    ? level == 84 && input is [(_, 1), (10000204, 40), (3167, 250), (3037, 3000)]
                        && script.Section("need material").Length == 0
                    : level == 90 && input is [(_, 1), (10158964, 10), (10159623, 40), (10157918, 10)]
                        && ReadPairs(script.Section("need material")) is [(10158964, 10)];
                if (!valid || script.Section("attach type") != "`[trade]`" || productScript.Section("attach type") != "`[trade]`"
                    || productScript.Section("rarity") != (soul ? "6" : "4") || weapon.TemplateId == product.Id)
                    throw new InvalidDataException("Unexpected guaranteed weapon recipe");
            }
            upgradeRule = ReadWeaponUpgrade(script, weapon, productScript, guaranteed);
            materials = materials.RemoveAt(0);
            if (productScript.Section("attach type") == "`[sealing]`")
            {
                template = ReadSealedEquipment(product.Id, productPath, LocalItemKind.Weapon);
            }
        }
        if (materials.Any(row => templates.Get(row.Key) is not { Kind: LocalItemKind.Stackable }
            || row.Key == upgradeRule?.FailureMaterial?.TemplateId))
            throw new InvalidDataException("Recipe requires unsupported materials");
        return new(id, level, materials, template, product.Count) { Upgrade = upgradeRule };
    }

    private LocalClient110RecipeDefinition ReadPetArtifactRecipe(uint id, GiftResourceScript recipe,
        (uint Id, uint Count)[] input, (uint Id, uint Count)[] output)
    {
        // 图纸和成品同品级。材料数量由原始配方提供，同名的绿色装备也必须按各自的产物编号解析。
        string rarity = recipe.Section("rarity");
        if (recipe.Section("attach type") != "`[account]`" || recipe.Section("minimum level") != "1"
            || recipe.Section("maintain ability") != "`normal`"
            || recipe.Fields.Any(field => field.Name is "success rate" or "bidding start price" or "need material")
            || input is not [(10343719, _), (10327283, _)] || input[0].Count != input[1].Count
            || (rarity, input[0].Count) is not (("2", 500) or ("3", 1500)) || output is not [(_, 1)])
            throw new InvalidDataException("Unsupported pet artifact recipe or materials");
        templates.Prepare(input.Select(row => row.Id).Append(id));
        if (templates.Get(id) is not { Kind: LocalItemKind.Stackable, FirstBagSlot: 65 }
            || input.Any(row => templates.Get(row.Id) is not { Kind: LocalItemKind.Stackable, FirstBagSlot: 121 }))
            throw new InvalidDataException("Pet artifact recipe or materials are unavailable");

        uint result = output[0].Id;
        string path = _texts.Resolve("equipment", result), text = _texts.Text(path);
        var product = new GiftResourceScript(text);
        if (product.Section("rarity") != rarity || product.Section("item category") != "`no random`"
            || product.Section("creature minimum level") != "1" || product.Section("attach type") != "`[sealing]`"
            || product.Section("trade limit") != "1 `[account equipped seal]`"
            || product.Fields.Any(field => field.Name is "trade limit max" or "trade only auction" or "expiration date"))
            throw new InvalidDataException("Unsupported sealed pet artifact recipe product");
        // 复用风暴掉落的宠物装备实例，保留封装状态，不赋予普通物品的交易权限。
        var artifact = LocalPvfSpecialTemplates.ParseGift(result, text, _texts.Hash(path), out long period);
        if (artifact.Kind != LocalSpecialItemKind.PetArtifact || !artifact.InitialSealed || period != 0
            || artifact.ResourceExpiration is not null || artifact.RelativeLifetimeSeconds != 0
            || artifact.DailyDeletion || artifact.WeeklyDeletionDay is not null)
            throw new InvalidDataException("Pet artifact recipe requires a permanent sealed artifact");
        return new(id, 1, input.ToImmutableArray(), null, 1) { PetArtifact = artifact };
    }

    private LocalClient110RecipeDefinition ReadGrowingWeapon(uint id, GiftResourceScript recipe,
        (uint Id, uint Count)[] input, (uint Id, uint Count)[] output)
    {
        if (input is not [(_, 1)] || output is not [(_, 1)] || recipe.Section("minimum level") != "105"
            || recipe.Section("maintain ability") != "`normal`" || recipe.Section("attach type") != "`[trade]`"
            || recipe.Section("need material").Length != 0
            || recipe.Fields.Any(f => f.Name is "success rate" or "fail output" or "purchase limit"))
            throw new InvalidDataException("Unrecognized Elven weapon recipe");

        uint from = input[0].Id, to = output[0].Id;
        templates.Prepare([id, from, to]);
        if (templates.Get(id) is not { Kind: LocalItemKind.Stackable, MinimumLevel: 105 }
            || templates.Get(from) is not { Kind: LocalItemKind.Weapon, MinimumLevel: 1, TradePolicy: null, InitialSealed: false } weapon
            || templates.Get(to) is not { Kind: LocalItemKind.Weapon, MinimumLevel: 105, TradePolicy: null, InitialSealed: false } product)
            throw new InvalidDataException("Missing Elven weapon or level 105 replacement");
        GiftResourceScript Read(uint key) => new(_texts.Text(_texts.Resolve("equipment", key)));
        var original = Read(from);
        var target = Read(to);
        // 同一武器类别的基础攻击参数会改变，按组名、子类型和职业匹配。
        if (original.Section("rarity") != "6" || original.Section("level linear ability") != "1 105"
            || target.Section("rarity") != "4" || original.Section("attach type") != "`[trade]`"
            || target.Section("attach type") != "`[trade]`" || original.Section("item group name").Length == 0
            || original.Section("item group name") != target.Section("item group name")
            || original.Section("sub type") != target.Section("sub type")
            || original.Section("usable job") != target.Section("usable job")
            || !uint.TryParse(original.Section("grow equipment fix grade seed"), NumberStyles.None,
                CultureInfo.InvariantCulture, out var seed) || seed == 0)
            throw new InvalidDataException("Elven weapon type or fixed grade does not match");

        // 固定品级来自成长武器资源。按图纸指定的等级写入四条属性，不能依赖无存档词条时的默认等级。
        var options = LocalClient110GrowthRules.BuildSeededOptions(product, _growth.Value, 1)
            ?? throw new InvalidDataException("Missing level 1 options for Devouring Origin weapon");
        ushort[] leaves = [options.Option0, options.Option1, options.Option2, options.Option3];
        var fields = target.Fields.Where(f => f.Name == "create random option").ToArray();
        if (fields.Length != leaves.Length || leaves.Any(x => x == 0)
            || fields.Where((field, n) => field.Value != FormattableString.Invariant($"{n + 1} -1 {leaves[n]}")).Any())
            throw new InvalidDataException("Devouring Origin requires four fixed growth options");
        return new(id, 105, [], product, 1)
        {
            Upgrade = new(weapon, 10000, null) { Growth = new(seed, options) }
        };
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

    private LocalClient110EquipmentUpgrade ReadWeaponUpgrade(GiftResourceScript recipe, LocalItemTemplate weapon,
        GiftResourceScript product, bool guaranteed)
    {
        var original = new GiftResourceScript(_texts.Text(_texts.Resolve("equipment", weapon.TemplateId)));
        var failure = ReadPairs(recipe.Section("fail output"));
        int chance = guaranteed ? 10000 : recipe.Section("success rate") switch { "1000" => 1000, "10000" => 10000, _ => 0 };
        if (chance == 0 || recipe.Section("maintain ability") != "`normal`"
            || original.Section("equipment type") != product.Section("equipment type")
            || guaranteed && (original.Section("rarity") != product.Section("rarity")
                || original.Section("sub type") != product.Section("sub type"))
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

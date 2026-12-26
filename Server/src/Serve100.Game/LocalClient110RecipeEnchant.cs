using System.Collections.Immutable;
using System.Security.Cryptography;

namespace Serve100.Game;

public sealed record LocalClient110WeaponGrowth(uint GradeSeed, LocalEpic110OptionState Options);
public sealed record LocalClient110WeaponUpgrade(LocalItemTemplate Weapon, int SuccessRate, LocalItemTemplate? FailureMaterial)
{
    public LocalClient110WeaponGrowth? Growth { get; init; }
}
public sealed record LocalClient110RecipeChance(int SuccessRate, long GoldCost, LocalItemTemplate? FailureMaterial,
    uint FailureCount, byte OzmaVariant = 0, ImmutableArray<uint> RemodelWeights = default)
{
    public int RemodelTotal => RemodelWeights.IsDefaultOrEmpty ? 0
        : RemodelWeights.Aggregate(0, (sum, weight) => checked(sum + (int)weight));
}
public sealed record LocalClient110RecipeDefinition(uint TemplateId, int MinimumLevel,
    ImmutableArray<(uint TemplateId, uint Count)> Materials, LocalItemTemplate? OrdinaryProduct, uint ProductCount)
{
    public LocalSpecialTemplate? PetArtifact { get; init; }
    public LocalItemTemplate Product => OrdinaryProduct ?? throw new InvalidDataException("Recipe output is a special inventory item");
    public uint ProductId => PetArtifact?.TemplateId ?? Product.TemplateId;
    public LocalClient110WeaponUpgrade? WeaponUpgrade { get; init; }
    public LocalClient110RecipeChance? Chance { get; init; }
    public int SuccessRate => WeaponUpgrade?.SuccessRate ?? Chance?.SuccessRate ?? 10000;
    public LocalItemTemplate? FailureMaterial => WeaponUpgrade?.FailureMaterial ?? Chance?.FailureMaterial;
}
public sealed record LocalClient110RecipeCommand(ushort Sequence, ushort Slot, ushort Count,
    LocalItemAsset Source, LocalClient110RecipeDefinition Definition, uint QualitySeed = 1) : SessionCommand
{
    public LocalItemAsset? Weapon { get; init; }
    public int? Draw { get; init; }
    public int? RemodelDraw { get; init; }
    public ImmutableArray<uint> ExtraQualities { get; init; } = [];
    public bool FailedRoll => Draw >= Definition.SuccessRate;
}
public sealed record LocalClient110PortableEnchantCommand(ushort Sequence, LocalItemAsset Card, LocalItemAsset Target,
    LocalItemAsset Device, LocalEquipmentEnchantDefinition Enchant, LocalEquipmentCraftEquipmentDefinition Equipment) : SessionCommand;
public sealed record LocalClient110WorkshopPlan(SessionCommand Request, LocalAssetsSnapshot Assets, DateTimeOffset Time,
    LocalChannelTownScene? TownScene)
{
    public LocalSpecialAssetsState? Special { get; init; }
    public LocalCharacter ApplyTo(LocalCharacter character) => Special is null ? character :
        character with { Gameplay = character.Gameplay with { SpecialAssets = Special } };
}
public sealed record LocalClient110WorkshopChange(LocalAssetsSnapshot Assets, ImmutableArray<LocalAssetDebit> Debits,
    LocalSpecialAssetsState? Special = null);

public sealed record LocalClient110WorkshopReplay(SessionCommand Request, long Revision, long AccountRevision,
    ushort CharacterId) : IModuleState;
public sealed record LocalClient110WorkshopOutcome(string Status, LocalAccountSnapshot Account, LocalAssetsSnapshot? Assets,
    ImmutableArray<LocalAssetDebit> Debits = default, uint ProductId = 0, LocalClient110WorkshopReplay? Replay = null,
    string? Reason = null) : IModuleOutcome
{
    public bool FailedRoll { get; init; }
    public ImmutableArray<LocalSpecialAsset> Artifacts { get; init; } = [];
    public ImmutableArray<IModuleState> StateChanges => Status == "Used" && Assets is not null && Replay is not null
        ? [Account, Assets, Replay] : [];
}

public sealed class LocalClient110RecipeEnchantExecutor(ILocalAssetsStore store, ICommandExecutor inner,
    Func<int, int>? recipeDraw = null) : ICommandExecutor
{
    public static LocalItemAsset? RecipeWeapon(LocalAssetsSnapshot before, LocalClient110RecipeDefinition definition)
    {
        if (definition.WeaponUpgrade is not { } upgrade) return null;
        // C25 没有武器槽位。即使第二把被锁定，也不能替玩家决定消耗哪一把。
        var matches = LocalItemRules.All(before).Where(item => item.Location == 0
            && item.Template.TemplateId == upgrade.Weapon.TemplateId && LocalItemQuickSlots.OpenInventory(item, before)).ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidDataException("Recipe needs exactly one matching bag weapon");
    }

    private static LocalItemAsset WithoutCardStage(LocalItemAsset item) =>
        item.Attributes.EnchantUpgradeCount == 0 ? item : item with
        {
            Attributes = item.Attributes with { EnchantUpgradeCount = 0 }, Raw119 = item.Raw119.SetItem(18, 0)
        };

    private static LocalItemAsset ValidateWeapon(LocalAssetsSnapshot before, LocalClient110RecipeCommand request)
    {
        var upgrade = request.Definition.WeaponUpgrade!;
        var weapon = RecipeWeapon(before, request.Definition)!;
        var a = weapon.Attributes;
        // Elven growth weapons cannot be crafted or enchanted. Never erase a legacy item's unexpected upgrades.
        var transferable = upgrade.Growth is null
            ? new LocalItemAttributes(a.QualitySeed, a.Durability, a.Reinforcement, a.Forge,
                a.AmplificationType, a.AmplificationValue, a.Enchantment) { EnchantUpgradeCount = a.EnchantUpgradeCount }
            : new LocalItemAttributes(a.QualitySeed, a.Durability);
        if (request.Count != 1 || request.Definition.ProductCount != 1 || request.Definition.Product.Kind != LocalItemKind.Weapon
            || request.Weapon is null || !LocalItemRules.Same(request.Weapon, weapon) || weapon.Count != 1
            || weapon.Template.Kind != LocalItemKind.Weapon || weapon.Template.ResourceHash != upgrade.Weapon.ResourceHash
            || weapon.Template.TradePolicy is not null || weapon.Template.RentalWeapon || weapon.Template.InitialSealed
            || upgrade.SuccessRate is not (1000 or 10000)
            || a != transferable || !LocalEquipmentCraftRules.Ordinary(weapon)
            || !LocalItemTradeRules.MatchesEquipmentCore(weapon) || !LocalItemRules.SupportedNew(WithoutCardStage(weapon)))
            throw new InvalidDataException("Weapon is changed, protected, or has attributes not covered by this upgrade");
        return weapon;
    }

    private static void ValidateRoll(LocalClient110RecipeCommand request)
    {
        var recipe = request.Definition;
        // A native recipe acknowledgement contains one outcome for the entire request.
        bool chanceRoll = recipe.SuccessRate < 10000;
        if (chanceRoll && (request.Count != 1 || request.Draw is not (>= 0 and < 10000))
            || !chanceRoll && request.Draw is not null)
            throw new InvalidDataException("Missing or invalid single recipe draw");
        if (recipe.PetArtifact is { } artifact)
        {
            if (recipe.OrdinaryProduct is not null || recipe.WeaponUpgrade is not null || recipe.Chance is not null
                || request.Weapon is not null || recipe.ProductCount != 1 || artifact.Kind != LocalSpecialItemKind.PetArtifact
                || !artifact.InitialSealed || request.ExtraQualities.Length + 1 != request.Count)
                throw new InvalidDataException("Invalid pet artifact recipe");
        }
        else if (recipe.OrdinaryProduct is null || !request.ExtraQualities.IsEmpty)
            throw new InvalidDataException("Invalid ordinary recipe");
        if (recipe.Chance is { } chance)
        {
            var product = recipe.Product;
            if (recipe.WeaponUpgrade is not null || request.Weapon is not null || recipe.ProductCount != 1
                || product.Kind != LocalItemKind.Equipment || chance.SuccessRate is not (1000 or 3000 or 4000)
                || chance.GoldCost < 0 || (chance.FailureMaterial is null) != (chance.FailureCount == 0)
                || chance.FailureMaterial is { Kind: not LocalItemKind.Stackable }
                || chance.OzmaVariant != (product.OzmaFilmVariants?.Third ?? 0))
                throw new InvalidDataException("Invalid chance equipment recipe");
            if (!chance.RemodelWeights.IsDefaultOrEmpty)
            {
                if (chance.OzmaVariant != 0 || chance.RemodelWeights.Length > 6 || chance.RemodelTotal == 0)
                    throw new InvalidDataException("Invalid recipe remodel distribution");
                if (!request.FailedRoll)
                {
                    if (request.RemodelDraw is not >= 0 || request.RemodelDraw >= chance.RemodelTotal)
                        throw new InvalidDataException("Missing or invalid remodel draw");
                    return;
                }
            }
        }
        if (request.RemodelDraw is not null)
            throw new InvalidDataException("Unexpected remodel draw");
    }

    private static LocalAssetGrant CreateProduct(LocalClient110RecipeCommand request, DateTimeOffset now)
    {
        var recipe = request.Definition;
        var growth = recipe.WeaponUpgrade?.Growth;
        var grant = LocalGiftBoxRules.Grant(recipe.Product, checked(recipe.ProductCount * request.Count), now,
            growth?.GradeSeed ?? request.QualitySeed);
        if (growth is not null)
            return grant with { Attributes = grant.Attributes with { Epic110Options = growth.Options } };
        if (recipe.Chance is not { } chance) return grant;
        if (chance.OzmaVariant != 0)
            return grant with { Raw119 = grant.Raw119.SetItem(114, chance.OzmaVariant) };
        if (request.RemodelDraw is not { } draw) return grant;
        for (byte stage = 0; stage < chance.RemodelWeights.Length; stage++)
        {
            draw -= checked((int)chance.RemodelWeights[stage]);
            if (draw < 0)
                return grant with { Attributes = grant.Attributes with { Reinforcement = stage }, Raw119 = grant.Raw119.SetItem(10, stage) };
        }
        throw new InvalidDataException("Remodel draw exceeds the recipe distribution");
    }

    public static LocalClient110WorkshopChange PlanRecipe(
        LocalAccountSnapshot account, LocalAssetsSnapshot before, LocalClient110RecipeCommand request, DateTimeOffset now)
    {
        ValidateRoll(request);
        var definition = request.Definition;
        var cost = new LocalWalletChange(Gold: -(definition.Chance?.GoldCost ?? 0));
        var rows = LocalItemRules.All(before);
        var source = RequireCurrent(rows, request.Source, now);
        if (!LocalItemQuickSlots.OpenInventory(source, before) || source.Slot != request.Slot || source.Template.Kind != LocalItemKind.Stackable
            || source.Template.TemplateId != definition.TemplateId || account.Selected!.Level < definition.MinimumLevel
            || !LocalItemRules.OrdinaryUsable(source) || account.Selected.Level < source.Template.MinimumLevel
            || !LocalItemRules.PermitsJob(source.Template, account.Selected.Job)
            || request.Count == 0 || source.Count < request.Count)
            throw new InvalidDataException("Recipe design or count is not eligible");
        var debits = ImmutableArray.CreateBuilder<LocalAssetDebit>();
        debits.Add(new(source.InstanceId, request.Count, source));
        var weapon = definition.WeaponUpgrade is null ? null : ValidateWeapon(before, request);
        // 失败表退回原武器时，保留同一实例和全部属性，不先删除再创建。
        if (weapon is not null && !request.FailedRoll)
            debits.Add(new(weapon.InstanceId, 1, weapon));
        foreach (var material in definition.Materials)
        {
            uint left = checked(material.Count * request.Count);
            foreach (var row in rows.Where(row => (LocalItemQuickSlots.OpenInventory(row, before) || LocalSharedMaterialRules.IsShared(row))
                         && row.InstanceId != source.InstanceId
                         && row.Template.TemplateId == material.TemplateId && row.Template.Kind == LocalItemKind.Stackable
                         && IsUsable(row, now) && (LocalSharedMaterialRules.IsShared(row)
                             ? LocalSharedMaterialRules.Plain(row) : LocalItemRules.OrdinaryUsable(row))).OrderBy(row => row.Slot))
            {
                uint take = Math.Min(left, row.Count);
                debits.Add(new(row.InstanceId, take, row));
                left -= take;
                if (left == 0) break;
            }
            if (left != 0) throw new InvalidDataException("Required recipe materials are missing");
        }
        var frozenDebits = debits.ToImmutable();
        if (request.FailedRoll)
        {
            ImmutableArray<LocalAssetGrant> returns = definition.FailureMaterial is { } material
                ? [LocalGiftBoxRules.Grant(material, definition.Chance?.FailureCount ?? 1, now)] : [];
            return new(LocalAssetMutations.PlanChange(account, before, frozenDebits, returns, cost,
                preferQuickSlots: false, debitTime: now), frozenDebits);
        }
        if (definition.PetArtifact is { } artifact)
        {
            var character = account.Selected!;
            var gifts = ImmutableArray.CreateBuilder<LocalSpecialAssetGrant>(request.Count);
            gifts.Add(LocalGiftSpecialRewards.Artifact(artifact, now, request.QualitySeed));
            foreach (var seed in request.ExtraQualities)
                gifts.Add(LocalGiftSpecialRewards.Artifact(artifact, now, seed));
            var next = character with { Gameplay = LocalSpecialAssetsRules.PlanGrant(character.Gameplay, gifts.MoveToImmutable()) };
            var paid = LocalAssetMutations.PlanChange(account, before, frozenDebits, [], cost, nextCharacter: next, debitTime: now);
            return new(paid, frozenDebits, next.Gameplay.SpecialAssets);
        }
        var grant = CreateProduct(request, now);
        var assets = LocalAssetMutations.PlanChange(account, before, frozenDebits, [grant], cost,
            preferQuickSlots: false, debitTime: now);
        if (weapon is not null && definition.WeaponUpgrade!.Growth is null)
        {
            var inherited = grant.Attributes with
            {
                Reinforcement = weapon.Attributes.Reinforcement, Forge = weapon.Attributes.Forge,
                AmplificationType = weapon.Attributes.AmplificationType, AmplificationValue = weapon.Attributes.AmplificationValue,
                Enchantment = weapon.Attributes.Enchantment, EnchantUpgradeCount = weapon.Attributes.EnchantUpgradeCount
            };
            assets = LocalItemRules.WithItems(assets, LocalItemRules.All(assets).Select(row => row.InstanceId == Guid.Empty
                && row.Template == definition.Product ? LocalEquipmentCraftRules.WithAttributes(row, inherited) : row));
        }
        return new(assets, frozenDebits);
    }

    public static LocalClient110WorkshopChange PlanEnchant(
        LocalAccountSnapshot account, LocalAssetsSnapshot before, LocalClient110PortableEnchantCommand request, DateTimeOffset now)
    {
        var rows = LocalItemRules.All(before);
        var card = RequireCurrent(rows, request.Card, now);
        var target = RequireCurrent(rows, request.Target, now);
        var device = RequireCurrent(rows, request.Device, now);
        var enchant = request.Enchant;
        var equipment = request.Equipment;
        byte stage = card.Attributes.EnchantUpgradeCount;
        if (!LocalItemQuickSlots.OpenInventory(card, before) || !LocalItemQuickSlots.OpenInventory(device, before)
            || card.InstanceId == device.InstanceId || !LocalItemRules.OrdinaryUsable(device)
            || account.Selected!.Level < device.Template.MinimumLevel || !LocalItemRules.PermitsJob(device.Template, account.Selected.Job)
            || card.Template.Kind != LocalItemKind.Stackable || device.Template.Kind != LocalItemKind.Stackable
            // 便携附魔与宝珠附魔一样仅替换卡片字段。神话装备须匹配当前装备定义，
            // 并由打造规则校验原有词条档案与五字节尾部，不能直接丢弃尾部再判断。
            || target.Location != 3 && !LocalItemQuickSlots.OpenInventory(target, before)
            || !LocalEquipmentCraftRules.Ordinary(target, allowMythology: true)
            || equipment.ResourceHash != target.Template.ResourceHash
            || (target.Template.WornSlotIsNative || target.Template.Kind == LocalItemKind.Weapon || target.Attributes.Mythology is not null)
                && equipment.TargetEquipmentSlot != target.Template.WornSlot
            || target.Attributes.Mythology is not null && equipment.Rarity != 7
            || enchant.CardTemplateId != card.Template.TemplateId || equipment.TemplateId != target.Template.TemplateId
            || target.Attributes.TitleEnchant is null && target.Attributes.Enchantment == card.Template.TemplateId
                && target.Attributes.EnchantUpgradeCount == stage
            || card.Raw119[18] != stage || !enchant.UpgradeLevels.Contains(stage)
            || !LocalItemRules.OrdinaryUsable(card with { Attributes = card.Attributes with { EnchantUpgradeCount = 0 },
                Raw119 = card.Raw119.SetItem(18, 0) })
            || !enchant.EquipmentTypes.Contains(equipment.EquipmentType, StringComparer.OrdinalIgnoreCase)
            || !enchant.TargetRarities.IsEmpty && !enchant.TargetRarities.Contains(equipment.Rarity)
            || !enchant.TargetTemplateIds.IsEmpty && !enchant.TargetTemplateIds.Contains(equipment.TemplateId)
            || !enchant.LimitedTemplateIds.IsEmpty && !enchant.LimitedTemplateIds.Contains(equipment.TemplateId))
            throw new InvalidDataException("Portable enchant card or equipment is not eligible");
        ImmutableArray<LocalAssetDebit> debits = [new(card.InstanceId, 1, card), new(device.InstanceId, 1, device)];
        var debited = LocalAssetMutations.PlanChange(account, before, debits, [], new(), debitTime: now);
        var changed = LocalTitleEnchantCore.WithoutState(target);
        changed = LocalEquipmentCraftRules.WithAttributes(changed,
            changed.Attributes with { Enchantment = card.Template.TemplateId, EnchantUpgradeCount = stage });
        return new(LocalItemRules.WithItems(debited, LocalItemRules.All(debited)
            .Select(row => row.InstanceId == target.InstanceId ? changed : row)), debits);
    }

    public static void ValidatePlan(LocalAccountSnapshot account, LocalAssetsSnapshot before, LocalClient110WorkshopPlan plan)
    {
        var expected = plan.Request switch
        {
            LocalClient110RecipeCommand recipe => PlanRecipe(account, before, recipe, plan.Time),
            LocalClient110PortableEnchantCommand enchant => PlanEnchant(account, before, enchant, plan.Time),
            _ => throw new InvalidDataException("Invalid recipe or portable enchant write proof")
        };
        if (!LocalItemRules.SameAssets(expected.Assets, plan.Assets)
            || (expected.Special is null ? plan.Special is not null
                : plan.Special is null || !LocalSpecialAssetsRules.SameState(expected.Special, plan.Special)))
            throw new InvalidDataException("Recipe or portable enchant assets differ from their frozen plan");
    }

    public static LocalAssetsSnapshot RestoreEnchantTarget(LocalAssetsSnapshot before, LocalAssetsSnapshot next,
        LocalClient110WorkshopPlan plan)
    {
        // 完整计划已逐字段重算。普通新物品校验只需剥离已由该计划核验的原卡升级次数。
        if (plan.Request is LocalClient110RecipeCommand { FailedRoll: false, Weapon.Attributes.EnchantUpgradeCount: > 0 } recipe)
            return LocalItemRules.WithItems(next, LocalItemRules.All(next).Select(row => row.InstanceId == Guid.Empty
                && row.Template == recipe.Definition.Product ? WithoutCardStage(row) : row));
        if (plan.Request is not LocalClient110PortableEnchantCommand enchant) return next;
        var original = LocalItemRules.All(before).Single(row => row.InstanceId == enchant.Target.InstanceId);
        return LocalItemRules.WithItems(next, LocalItemRules.All(next)
            .Select(row => row.InstanceId == original.InstanceId ? original : row));
    }

    private static LocalItemAsset RequireCurrent(ImmutableArray<LocalItemAsset> rows, LocalItemAsset expected, DateTimeOffset now)
        => rows.SingleOrDefault(row => row.Location == expected.Location && row.Slot == expected.Slot
            && LocalItemRules.Same(row, expected) && IsUsable(row, now))
            ?? throw new InvalidDataException("Recipe or enchant item changed, is locked, or expired");

    private static bool IsUsable(LocalItemAsset row, DateTimeOffset now)
        => !row.Attributes.Locked && row.Count > 0
            && !LocalFixedExpirationPolicy.IsExpired(row, now.ToUnixTimeSeconds());

    public async ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
    {
        if (command is not (LocalClient110RecipeCommand or LocalClient110PortableEnchantCommand))
            return await inner.ExecuteAsync(command, context, token);
        var account = context.Snapshot.Get<LocalAccountSnapshot>() ?? LocalAccountSnapshot.Empty(context.SessionId);
        var before = context.Snapshot.Get<LocalAssetsSnapshot>();
        CommandEffect Reject(string status, string? reason = null)
            => new("Client110RecipeEnchant", new LocalClient110WorkshopOutcome(status, account, before, Reason: reason));
        if (!LocalEntryRules.Owns(account, context.SessionId)) return Reject("LeaseLost");
        var townScene = LocalChannelTownScene.CaptureTown(context, account);
        if ((LocalChannelTownScene.RequiresScene(context) && townScene is null)
            || !LocalAssetsRules.CanMove(account, context.Snapshot.Get<LocalDungeonState>(),
                context.Snapshot.Get<LocalTownRecovery>(), townScene))
            return Reject("Rejected", "Recipe and portable enchant require a confirmed living channel town");
        try
        {
            before = await store.ReadAssetsAsync(account, before, token);
            LocalAssetsRules.Validate(before, account);
            if (context.Snapshot.Get<LocalClient110WorkshopReplay>() is { } replay && replay.Request == command
                && replay.Revision == before.Revision && replay.AccountRevision == before.AccountRevision
                && replay.CharacterId == before.CharacterId)
                return Reject("Replay");
            LocalEquipmentCraftRules.RequireTown(account, townScene);
            var now = DateTimeOffset.UtcNow;
            var frozen = command;
            LocalClient110WorkshopChange plan;
            if (command is LocalClient110RecipeCommand { Definition.SuccessRate: < 10000 } chance)
            {
                // 先证明两种结果都能容纳，防止利用满包强制抽到指定结果。事务复核只读已确定的抽取值。
                int Roll(int total)
                {
                    int result = recipeDraw?.Invoke(total) ?? RandomNumberGenerator.GetInt32(total);
                    return result >= 0 && result < total ? result : throw new InvalidDataException("Recipe draw outside the resource denominator");
                }
                int stages = chance.Definition.Chance?.RemodelTotal ?? 0;
                var won = PlanRecipe(account, before, chance with { Draw = 0, RemodelDraw = stages > 0 ? 0 : null }, now);
                var lost = PlanRecipe(account, before, chance with { Draw = 9999 }, now);
                var rolled = chance with { Draw = Roll(10000) };
                if (!rolled.FailedRoll && stages > 0)
                {
                    rolled = rolled with { RemodelDraw = Roll(stages) };
                    won = PlanRecipe(account, before, rolled, now);
                }
                frozen = rolled;
                plan = rolled.FailedRoll ? lost : won;
            }
            else plan = command is LocalClient110RecipeCommand recipe ? PlanRecipe(account, before, recipe, now)
                : PlanEnchant(account, before, (LocalClient110PortableEnchantCommand)command, now);
            if (plan.Debits.Length > byte.MaxValue)
                return Reject("Rejected", "Too many recipe material slots");
            var proof = new LocalClient110WorkshopPlan(frozen, plan.Assets, now, townScene) { Special = plan.Special };
            var character = proof.ApplyTo(account.Selected!);
            var write = await store.PrepareClient110WorkshopAsync(account, before, proof, token);
            try
            {
                LocalPreparedGameplayProof.Validate(write, account, before, character, plan.Assets);
                var saved = write.ProposedAssets;
                var nextReplay = new LocalClient110WorkshopReplay(command, saved.Revision, saved.AccountRevision, saved.CharacterId);
                var used = frozen as LocalClient110RecipeCommand;
                bool failed = used?.FailedRoll == true;
                uint product = failed ? used!.Definition.FailureMaterial?.TemplateId ?? 0
                    : used?.Definition.ProductId ?? 0;
                // Only the new pet slots belong in ACK25, including when a matching item was already in the bag.
                var artifacts = plan.Special?.Items.Where(row => row.InstanceId == Guid.Empty)
                    .Select(added => write.ProposedAccount.Selected!.Gameplay.SpecialAssets.Items
                        .Single(item => item.Location == added.Location && item.Slot == added.Slot)).ToImmutableArray() ?? [];
                var success = new CommandEffect("Client110RecipeEnchant", new LocalClient110WorkshopOutcome("Used",
                    write.ProposedAccount, saved, plan.Debits, product, nextReplay) { FailedRoll = failed, Artifacts = artifacts });
                return new("Client110RecipeEnchant", Prepared: new LocalDungeonPreparedEffect(write, success,
                    Reject("PersistenceFailure", "Commit rolled back")));
            }
            catch { write.Dispose(); throw; }
        }
        catch (LocalEntryLeaseException) { return Reject("LeaseLost"); }
        catch (LocalEntryPersistenceException ex) { return Reject("PersistenceFailure", ex.Phase); }
        catch (InvalidDataException ex) { return Reject("Rejected", ex.Message); }
        catch (OverflowException) { return Reject("Rejected", "Recipe quantity exceeds supported limits"); }
    }
}

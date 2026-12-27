namespace Serve100.Game;

internal static class LocalGrowthGuideEquipmentRules
{
    internal const string ConfirmedFact = "growth-guide-equipment:v1";
    private const ushort RegisterCustomOption = 21346;
    internal const ushort InheritEquipment = 21352;
    private const ushort CraftBakalWeapon = 21391;
    private const ushort ChangeBakalOption = 21392;
    private const ushort UpgradeSeonEquipment = 21395;
    private const ushort ChangeMistGearOption = 21405;
    private static ReadOnlySpan<ushort> SpecificityByPoints => [21396, 21410, 21411];

    internal static LocalActiveQuest Confirm(LocalActiveQuest active) =>
        active with { Remaining = [0], Receipts = active.Receipts.Add(ConfirmedFact) };

    private static LocalGameplayProfile Record(LocalGameplayProfile profile, ushort id)
    {
        var quests = profile.Quests;
        if (!quests.Active.TryGetValue(id, out var active) || quests.Cleared.GetValueOrDefault(id) != 0
            || active.Remaining is not [0 or 1] || active.Receipts.Contains(ConfirmedFact))
            return profile;
        return profile with { Quests = quests with { Active = quests.Active.SetItem(id, Confirm(active)) } };
    }

    internal static LocalGameplayProfile RecordCustomOption(LocalGameplayProfile profile) =>
        Record(profile, RegisterCustomOption);

    internal static LocalGameplayProfile RecordMistGearOptionChange(LocalGameplayProfile profile) =>
        Record(profile, ChangeMistGearOption);

    // Record the completed action in its equipment transaction. Owning a weapon
    // or seeing a furnace preview does not establish how the item was obtained.
    internal static LocalClient110GrowthPlan RecordEquipmentBook(LocalClient110GrowthPlan plan)
    {
        ushort id = plan.Request switch
        {
            LocalClient110BakalWeaponCraftCommand => CraftBakalWeapon,
            LocalClient110BakalWeaponOptionChangeCommand => ChangeBakalOption,
            LocalClient110SeonUpgradeCommand => UpgradeSeonEquipment,
            _ => 0
        };
        if (id == 0) return plan;
        var profile = Record(plan.Character.Gameplay, id);
        return ReferenceEquals(profile, plan.Character.Gameplay) ? plan
            : plan with { Character = plan.Character with { Gameplay = profile } };
    }

    // The objective is allocating points, not unlocking tiers or keeping them active.
    // Preserve the last saved selection on an upgraded player's first reset, too.
    internal static LocalGameplayProfile RecordSpecificity(LocalGameplayProfile before, LocalGameplayProfile after)
    {
        int points = Math.Max(LocalEquipmentSpecificityRules.ReadSelection(before).SelectedCount,
            LocalEquipmentSpecificityRules.ReadSelection(after).SelectedCount);
        for (int i = 0; i < points && i < SpecificityByPoints.Length; i++)
            after = Record(after, SpecificityByPoints[i]);
        return after;
    }

    internal static bool Supports(LocalQuestDefinition quest)
    {
        if (quest is not { Client110Verified: true, Kind: LocalQuestKind.ClientAction })
            return false;
        if (quest is { ObjectiveType: "equipped item index", Subtype: 2 } && quest.Data.IsDefaultOrEmpty)
            return quest is { Id: 9168, Grade: "guide" } or { Id: 21342 or 21343, Grade: "110lv growth guide" };
        if (quest.Grade != "110lv growth guide")
            return false;
        if (quest.ObjectiveType == "equipment system" && quest is
            { Id: RegisterCustomOption, Subtype: 5, Data: [1] }
            or { Id: InheritEquipment, Subtype: 7, Data: [1], AccountShared: true }
            or { Id: CraftBakalWeapon, Subtype: 12, Data: [1] }
            or { Id: ChangeBakalOption, Subtype: 13, Data: [-1] }
            or { Id: ChangeMistGearOption, Subtype: 16, Data: [1], AccountShared: true }
            or { Id: UpgradeSeonEquipment, Subtype: 6, Data: [1] })
            return true;
        if (quest is { ObjectiveType: "equipment system", Subtype: 15, Data: [int points] })
            return points > 0 && points <= SpecificityByPoints.Length && SpecificityByPoints[points - 1] == quest.Id;
        if (quest is { Id: 21333, ObjectiveType: "contract", Subtype: -1, Data: [1] })
            return true;
        if (quest.ObjectiveType != "new equipped item" || quest.Data.IsDefaultOrEmpty)
            return false;

        var data = quest.Data.AsSpan();
        if (quest.Subtype == 10)
            return quest.Id == 21394 && data.Length > 1 && data[0] == 1 && data[1..].IndexOfAnyExceptInRange(1, 255) < 0;
        if (quest.Subtype == 4)
        {
            if (data.Length < 4 || data.Length % 3 != 1 || data[0] is < 1 or > 12)
                return false;
            for (int i = 1; i < data.Length; i += 3)
            {
                int maximumOptionLevel = data[i + 1] switch { 105 => 80, 110 => 40, _ => 0 };
                if (!OrdinarySlot(data[i]) || data[i + 2] < 1 || data[i + 2] > maximumOptionLevel)
                    return false;
            }
            return true;
        }
        if (quest.Subtype == 5)
            return data.Length == 4 && data[0] == 1 && OrdinarySlot(data[1]) && data[2] == 2 && data[3] > 0;
        if (quest.Subtype is 1 or 7)
        {
            bool validCount = data[0] is >= 1 and <= 12 || (quest.Subtype == 7 && data[0] == -1);
            if (data.Length < 3 || data.Length % 2 == 0 || !validCount)
                return false;
            for (int i = 1; i < data.Length; i += 2)
                if (!OrdinarySlot(data[i]) || data[i + 1] <= 0)
                    return false;
            return true;
        }

        // These original subtype 3 rows enable every quality at level 1.
        if (quest.Subtype != 3)
            return false;
        if (data.Length == 10)
            return data[0] == 1 && data[1] is 22 or 23 or 25 && data[2..].IndexOfAnyExcept(1) < 0;
        return data.Length == 28 && data[0] == 3
            && data[1] == 27 && data[2..10].IndexOfAnyExcept(1) < 0
            && data[10] == 28 && data[11..19].IndexOfAnyExcept(1) < 0
            && data[19] == 29 && data[20..].IndexOfAnyExcept(1) < 0;
    }

    private static bool OrdinarySlot(int slot) => slot is 12 or >= 14 and <= 23 or 25;

    internal static bool Complete(LocalCharacter character, LocalAssetsSnapshot assets,
        LocalQuestDefinition quest, LocalActiveQuest active, ILocalQuestCatalog catalog)
    {
        if (active.Receipts.Contains(ConfirmedFact))
            return true;
        if (quest.ObjectiveType == "equipment system")
            return quest.Subtype == 15
                && LocalEquipmentSpecificityRules.ReadSelection(character.Gameplay).SelectedCount >= quest.Data[0];
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (quest.ObjectiveType == "contract")
            return assets.Premium.CrystalExpiresAt > now;
        if (quest.ObjectiveType == "equipped item index")
        {
            var rows = character.Gameplay.SpecialAssets.Items;
            foreach (var worn in rows)
            {
                if (worn is not { Location: 3, Slot: >= LocalRuneAssetsRules.FirstWornSlot and <= LocalRuneAssetsRules.LastWornSlot,
                    Template.Kind: LocalSpecialItemKind.RuneTotem } || LocalFixedExpirationPolicy.IsExpired(worn, now))
                    continue;
                if (quest.Id != 21343)
                    return true;
                int first = 320 + (worn.Slot - LocalRuneAssetsRules.FirstWornSlot) * 3;
                if (rows.Any(r => r.Location == 46 && r.Slot >= first && r.Slot < first + 3
                    && r.Template.Kind == LocalSpecialItemKind.RuneStone && !LocalFixedExpirationPolicy.IsExpired(r, now)))
                    return true;
            }
            return false;
        }
        if (quest.Subtype == 3 && quest.Data[0] == 3)
        {
            var special = character.Gameplay.SpecialAssets.Items;
            for (ushort slot = 27; slot <= 29; slot++)
                if (!special.Any(item => item.Location == 3 && item.Slot == slot
                    && item.Template.WornSlot == slot && item.Template.Kind == LocalSpecialItemKind.PetArtifact
                    && !LocalFixedExpirationPolicy.IsExpired(item, now)))
                    return false;
            return true;
        }

        int requiredCount = quest.Subtype == 7 && quest.Data[0] == -1 ? 1 : quest.Data[0];
        int matched = 0;
        foreach (var item in assets.Worn)
        {
            if (!LocalItemRules.WearSlot(item) || LocalFixedExpirationPolicy.IsExpired(item, now))
                continue;
            if (Matches(quest, item, assets, catalog) && ++matched >= requiredCount)
                return true;
        }
        return false;
    }

    private static bool Matches(LocalQuestDefinition quest, LocalItemAsset item, LocalAssetsSnapshot assets, ILocalQuestCatalog catalog)
    {
        var data = quest.Data.AsSpan();
        // Opening the third option and registering the cosmetic weapon effect are separate actions.
        if (quest.Subtype == 10)
            return item.Slot == 12 && data[1..].Contains(catalog.ReadBakalFlameOption(item));
        if (quest.Subtype == 5)
            return item.Slot == data[1] && catalog.ReadEquipmentGrowthGuideCraftFame(item, assets) >= data[3];
        if (quest.Subtype == 3)
            return item.Slot == data[1];
        if (quest.Subtype == 4)
        {
            for (int i = 1; i < data.Length; i += 3)
                if (item.Slot == data[i] && item.Template.MinimumLevel == data[i + 1]
                    && catalog.ReadEquipmentOptionLevel(item) >= data[i + 2])
                    return true;
            return false;
        }

        uint template = quest.Subtype == 7
            ? item.Attributes.Amalgamation?.SourceTemplateId ?? 0
            : item.Template.TemplateId;
        for (int i = 1; i < data.Length; i += 2)
            if (item.Slot == data[i] && template == (uint)data[i + 1])
                return true;
        return false;
    }
}

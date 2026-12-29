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
        yield return ("110CN Seon costs skip expired inputs and debit the last valid second on replay", SeonMaterialDeadline);
        yield return ("110CN B702 carving rejects an ineligible donor rarity", () => CarveRarity(true));
        yield return ("110CN B702 carving accepts asymmetric source and target rarity lists", () => CarveRarity(false));
        yield return ("110CN B702 carving rejects an ineligible target rarity", () => CarveRarity(false, true));
        yield return ("110CN B703 Seon upgrade refuses a stale cross-part replacement", () => SeonMapping(true));
        yield return ("110CN B703 Seon upgrade retains the instance and reinforcement", () => SeonMapping(false));
        yield return ("110CN B704 fusion exchange cannot overburden the bag after template replacement", () => ExchangeWeight(true));
        yield return ("110CN B704 fusion exchange permits exact final weight", () => ExchangeWeight(false));
        yield return ("110CN B705 unregistered exchange group cannot spend MistGear options", () => MistMode(true));
        yield return ("110CN B705 MistGear accepts the existing form-change mode zero", () => MistMode(false));
        yield return ("110CN B706 MistGear form change cannot promote a level 105 item", () => MistTier(true));
        yield return ("110CN B706 MistGear level 105 group keeps the source tier", () => MistTier(false));
        yield return ("110CN B707 MistGear cannot carry a coat film onto a shoulder", () => MistFilm(true));
        yield return ("110CN B707 MistGear with a coat film can change within its part", () => MistFilm(false));
        yield return ("110CN B708 archer cannot transform worn MistGear into a job-incompatible result", () => MistWearer(true));
        yield return ("110CN B708 worn MistGear keeps an eligible replacement equipped", () => MistWearer(false));
        yield return ("110CN B709 identical MistGear selection preserves all collection entries", () => MistRepeat(true));
        yield return ("110CN B709 MistGear changes with a different final option", () => MistRepeat(false));
        yield return ("110CN B710 specificity rejects locked tier five even with one selected point", () => SpecificityTier(true));
        yield return ("110CN B710 specificity permits first-tier selection at the first threshold", () => SpecificityTier(false));
        yield return ("110CN B711 invalid specificity tab cannot erase an existing build", () => SpecificityReset(true));
        yield return ("110CN B711 specificity reset accepts the active tab", () => SpecificityReset(false));
        yield return ("110CN B712 level reroll cannot create option experience for ordinary armor", () => LevelReroll(true));
        yield return ("110CN B712 level reroll updates a supported equipment item", () => LevelReroll(false));
        yield return ("110CN B713 single change cannot write an arbitrary option when the pool is missing", () => SinglePool(true));
        yield return ("110CN B713 single change uses an available option and consumes one cube", () => SinglePool(false));
        yield return ("110CN B714 one-lock crystal cannot protect two options", () => CrystalLimit(true));
        yield return ("110CN B714 one-lock crystal protects exactly the requested lane", () => CrystalLimit(false));
        yield return ("110CN B714 automatic crystal selection cannot spend an insufficient lock tier", () => CrystalLimit(true, automatic: true));
        yield return ("110CN B714 one-lock crystal cannot act as a single option change cube", () => CrystalLimit(false, single: true));
        yield return ("110CN B715 mutated crystal retains expiration and instance restrictions", () => MutatedRestrictions(true));
        yield return ("110CN B715 mutated crystal resets crafting on an unrestricted item", () => MutatedRestrictions(false));
        yield return ("110CN B716 level reroll grants the honor glow at level eighty", () => LevelGlow(true));
        yield return ("110CN B716 level reroll below the cap preserves unrelated extra flags", () => LevelGlow(false));
        yield return ("110CN B717 transferred film retains the transport restriction on its new host", () => TransferFilm(true));
        yield return ("110CN B717 a transfer without fusion does not invent a transport restriction", () => TransferFilm(false));
        yield return ("110CN B718 unknown gacha subtype cannot spend a dragon flame cube", () => FlameMode(true));
        yield return ("110CN B718 Bakal exclusion mode spends exactly one cube", () => FlameMode(false));
        yield return ("110CN B718 other gacha kind cannot start a flame roll", () => FlameMode(false, 3));
        yield return ("110CN B719 exhausted exclusion pool cannot return a banned flame", () => FlamePool(true));
        yield return ("110CN B719 remaining flame candidate obeys current and excluded options", () => FlamePool(false));
        yield return ("110CN B720 a replaced film with identical lanes cannot receive an old flame", () => FlameSnapshot(true));
        yield return ("110CN B720 unchanged original film accepts its own flame candidate", () => FlameSnapshot(false));
        yield return ("110CN B721 keeping current flame clears the candidate without a save", () => FlameKeep(true));
        yield return ("110CN B721 keep-current cannot clear a pending roll after an option change", () => FlameKeep(false));
        yield return ("110CN B722 fusion cannot attach a still sealed piece of armor", () => FusionSeal(true));
        yield return ("110CN B722 fusion accepts a previously sealed item after unsealing", () => FusionSeal(false));
        yield return ("110CN B722 fusion target with unidentified amplification must be purified first", () => FusionSeal(false, true));
        yield return ("110CN B723 changed recipe cannot replace saved armor film with a MistGear refund", () => SeparationRecipe(true));
        yield return ("110CN B723 matching fusion recipe returns the saved armor film", () => SeparationRecipe(false));
        yield return ("110CN B724 a current dungeon blocks weapon option changes before debit", () => GrowthScene(true));
        yield return ("110CN B724 a retired dungeon does not block the current town owner", () => GrowthScene(false));
        yield return ("110CN B724 town recovery prevents a new weapon charge", () => GrowthScene(false, recovery: true));
        yield return ("110CN B724 pending channel placement prevents spending materials", () => GrowthScene(false, placing: true));
        yield return ("110CN B725 carving from a worn donor refreshes fame and specificity before ACK", () => CarveProjection(true));
        yield return ("110CN B725 bag-only carving does not refresh the equipped character", () => CarveProjection(false));
        yield break;
    }

    private static LocalClient110GrowthPlan BookPlan(LocalAccountSnapshot account, LocalAssetsSnapshot before,
        SessionCommand command, ILocalClient110GrowthCatalog catalog)
        => LocalClient110GrowthRules.Plan(account, before, command, catalog, 1_700_000_000, 7);

    private static Task SeonMaterialDeadline()
    {
        const long now = 1_700_000_000;
        var account = ReadyAccount();
        var item = MakeEquip(100051198, 0, 9, LocalItemKind.Equipment, 14, 105, epic110: new(2_808_799));
        var expired = MakeStack(10327283, 121, 2, fixedExpiry: now);
        var valid = MakeStack(10327283, 122, 3, fixedExpiry: now + 1);
        var before = MakeAssets(account, 20, item, expired, valid);
        var catalog = new FakeGrowthCatalog();
        catalog.SeonUpgrades[100051198] = new(100051198, 100051204, 2_808_798, 20, [new(10327283, 2)]);
        catalog.Templates[100051204] = EquipTemplate(100051204, LocalItemKind.Equipment, 14, 110);
        var plan = BookPlan(account, before, new LocalClient110SeonUpgradeCommand(1, 0, 9), catalog);
        LocalClient110GrowthRules.ValidatePlan(account, before, plan);
        Check.Equal(0L, plan.Assets.Gold);
        Check.Equal(2u, plan.Assets.Items.Single(r => r.InstanceId == expired.InstanceId).Count);
        Check.Equal(1u, plan.Assets.Items.Single(r => r.InstanceId == valid.InstanceId).Count);
        Check.Throws<InvalidDataException>(() => LocalClient110GrowthRules.ValidatePlan(account, before, plan with { UsedAt = now + 1 }));
        return Task.CompletedTask;
    }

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


    private sealed class ExchangeWeights : ILocalAssetCarryPolicy
    {
        public long GoldCarryLimit(byte level) => int.MaxValue;
        public long ItemWeight(uint id) => id == 100301599 ? 20 : 10;
    }

    private static Task ExchangeWeight(bool overweight)
    {
        var account = ReadyAccount();
        var item = MakeEquip(100301597, 0, 9, LocalItemKind.Equipment, 19, 105);
        var before = MakeAssets(account, 10, item) with { CarryLimits = new(new ExchangeWeights(), overweight ? 19 : 20) };
        var catalog = new FakeGrowthCatalog();
        catalog.FusionExchanges[6] = new(6, [100301597, 100301599], 10, []);
        catalog.Templates[100301599] = item.Template with { TemplateId = 100301599 };
        var cmd = new LocalClient110MistGearExchangeCommand(1, 9, 100301597, 0, 100301599, 6, 0, 0, 0, 0, 0);
        if (overweight) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, catalog));
        else Check.Equal(20L, LocalAssetCarryingRules.Weight(BookPlan(account, before, cmd, catalog).Assets));
        return Task.CompletedTask;
    }


    private static void MistChange(bool reject, uint group = 10, byte targetLevel = 105, bool fused = false,
        ushort part = 14, bool worn = false, ushort jobs = ushort.MaxValue, bool unchanged = false)
    {
        var item = MakeEquip(100051112, worn ? (byte)3 : (byte)0, worn ? (ushort)14 : (ushort)9,
            LocalItemKind.Equipment, 14, 105, fusion: fused ? new LocalAmalgamationState(100230903) { Group = 6 } : null,
            epic110: new(800_000, 40001, 40002, 40003, 40004, IsMistGear: true, ExtraFlags: 1));
        var account = worn ? ReadyAccount(item) : ReadyAccount();
        var hero = account.Selected!;
        ushort last = unchanged ? (ushort)40004 : (ushort)40005;
        hero = hero with { Job = worn ? (byte)16 : hero.Job, Gameplay = LocalCustomOptionCollectionRules.AddOptions(hero.Gameplay, part, [40001, 40002, 40003, last]) };
        account = account with { Selected = hero, Characters = [hero] };
        var before = MakeAssets(account, 0, item);
        var catalog = new FakeGrowthCatalog { Options = [40001, 40002, 40003, 40004, 40005] };
        uint destination = unchanged ? 100051112u : 100051198u;
        catalog.Templates[destination] = EquipTemplate(destination, LocalItemKind.Equipment, part, targetLevel) with { UsableJobs = jobs };
        var cmd = new LocalClient110MistGearExchangeCommand(1, item.Slot, 100051112, item.Location, destination, group,
            40001, 40002, 40003, last, 1);
        LocalAssetsRules.Validate(before, account);
        if (reject) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, catalog));
        else
        {
            var plan = BookPlan(account, before, cmd, catalog);
            var after = LocalItemRules.All(plan.Assets).Single();
            Check.True(after.InstanceId == item.InstanceId && after.Attributes.Epic110Options?.Option3 == last);
            Check.True(plan.Character.Gameplay.CustomOptionCollection.Values.All(n => n == 0));
        }
    }

    private static Task MistMode(bool unknown)
    {
        MistChange(unknown, group: unknown ? 999u : 0u);
        return Task.CompletedTask;
    }


    private static Task MistTier(bool promote)
    {
        MistChange(promote, group: promote ? 13u : 10u, targetLevel: promote ? (byte)110 : (byte)105);
        return Task.CompletedTask;
    }


    private static Task MistFilm(bool changePart)
    {
        MistChange(changePart, fused: true, part: changePart ? (ushort)15 : (ushort)14);
        return Task.CompletedTask;
    }


    private static Task MistWearer(bool wrongJob)
    {
        MistChange(wrongJob, worn: true, jobs: wrongJob ? (ushort)2 : ushort.MaxValue);
        return Task.CompletedTask;
    }


    private static Task MistRepeat(bool unchanged)
    {
        MistChange(unchanged, unchanged: unchanged);
        return Task.CompletedTask;
    }


    private static Task SpecificityTier(bool lockedTier)
    {
        var item = MakeEquip(100051204, 3, 14, LocalItemKind.Equipment, 14, 110, epic110: new(2_808_799));
        var account = ReadyAccount(item);
        var before = MakeAssets(account, 0, item);
        var cmd = new LocalClient110EquipmentSpecificitySaveCommand(1, 1, 1, lockedTier ? 0u : 1u, 0, 0, 0, lockedTier ? 9u : 0u, 0);
        if (lockedTier) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, new FakeGrowthCatalog()));
        else Check.Equal(1u, BookPlan(account, before, cmd, new FakeGrowthCatalog()).Character.Gameplay.EquipmentSpecificity!.Slot0);
        return Task.CompletedTask;
    }


    private static Task SpecificityReset(bool invalid)
    {
        var account = ReadyAccount();
        var hero = account.Selected!;
        hero = hero with { Gameplay = hero.Gameplay with { EquipmentSpecificity = new(1, 1, 0, 0, 0, 0) } };
        account = account with { Selected = hero, Characters = [hero] };
        var before = MakeAssets(account, 0);
        var cmd = new LocalClient110EquipmentSpecificitySaveCommand(1, invalid ? byte.MaxValue : (byte)1, 0, 0, 0, 0, 0, 0, 0);
        if (invalid) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, new FakeGrowthCatalog()));
        else Check.True(BookPlan(account, before, cmd, new FakeGrowthCatalog()).Character.Gameplay.EquipmentSpecificity is null);
        return Task.CompletedTask;
    }


    private static FakeGrowthCatalog CrystalCatalog(int mode = 0)
    {
        var catalog = new FakeGrowthCatalog { Options = [101, 102, 103, 104, 105] };
        catalog.Stackables[10343544] = new(10343544, Client110GrowthItemKind.OptionLotteryCrystal, mode);
        return catalog;
    }

    private static LocalAssetsSnapshot CrystalBag(LocalAccountSnapshot account)
        => MakeAssets(account, 0,
            MakeEquip(100051112, 0, 9, LocalItemKind.Equipment, 14, 105, epic110: new(120, 101, 102, 103, 104)),
            MakeStack(10343544, 65, 2, 65, 120));

    private static Task LevelReroll(bool ordinary)
    {
        var account = ReadyAccount();
        var before = CrystalBag(account);
        var catalog = CrystalCatalog();
        catalog.Equipment[100051112] = new(!ordinary);
        var cmd = new LocalClient110OptionLotteryCommand(1, 0, 9, 100051112, 0, IsLevelReroll: true);
        if (ordinary) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, catalog));
        else
        {
            var after = BookPlan(account, before, cmd, catalog).Assets;
            Check.True(after.Items.Single(r => r.Slot == 9).Attributes.Epic110Options!.OptionExp > 120);
            Check.Equal(1u, after.Items.Single(r => r.Slot == 65).Count);
        }
        return Task.CompletedTask;
    }


    private static Task SinglePool(bool missing)
    {
        var account = ReadyAccount();
        var before = CrystalBag(account);
        var catalog = new FakeGrowthCatalog { Options = missing ? [] : [101, 102, 103, 104, 105] };
        catalog.Stackables[10343544] = new(10343544, Client110GrowthItemKind.OptionLotteryCrystal);
        var cmd = new LocalClient110OptionLotteryCommand(1, 0, 9, 100051112, 0, 65, SingleChangeSlot: 0, SingleChangeOptionId: 105);
        if (missing) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, catalog));
        else
        {
            var after = BookPlan(account, before, cmd, catalog).Assets;
            Check.True(after.Items.Single(r => r.Slot == 9).Attributes.Epic110Options is { Option0: 105, Option1: 102 });
            Check.Equal(1u, after.Items.Single(r => r.Slot == 65).Count);
        }
        return Task.CompletedTask;
    }


    private static Task CrystalLimit(bool excess, bool single = false, bool automatic = false)
    {
        var account = ReadyAccount();
        var before = CrystalBag(account);
        var catalog = CrystalCatalog(1);
        var cmd = single
            ? new LocalClient110OptionLotteryCommand(1, 0, 9, 100051112, 0, 65, SingleChangeSlot: 0, SingleChangeOptionId: 105)
            : new LocalClient110OptionLotteryCommand(1, 0, 9, 100051112, excess ? (byte)3 : (byte)1, automatic ? ushort.MaxValue : (ushort)65);
        if (excess || single) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, catalog));
        else
        {
            var after = BookPlan(account, before, cmd, catalog).Assets;
            Check.Equal((ushort)101, after.Items.Single(r => r.Slot == 9).Attributes.Epic110Options!.Option0);
            Check.Equal(1u, after.Items.Single(r => r.Slot == 65).Count);
        }
        return Task.CompletedTask;
    }


    private static Task MutatedRestrictions(bool restricted)
    {
        var account = ReadyAccount();
        var item = MakeEquip(100051112, 0, 9, LocalItemKind.Equipment, 14, 105, reinforce: 10, epic110: new(1000, 101, 102, 103, 104));
        if (restricted)
        {
            var raw = item.Raw119.ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(56), 1_700_000_100);
            raw[96] = 1;
            item = item with
            {
                Attributes = item.Attributes with { BanTransportStone = true, DisjointRestricted = true, ExpiresAt = 1_700_000_100 },
                Raw119 = [..raw]
            };
        }
        var before = MakeAssets(account, 0, item, MakeStack(10343547, 65, 2, 65, 120));
        var catalog = new FakeGrowthCatalog { LotteryPool = [100051112, 100051198] };
        catalog.Templates[100051198] = item.Template with { TemplateId = 100051198 };
        catalog.Stackables[10343547] = new(10343547, Client110GrowthItemKind.EquipmentLotteryCrystal);
        var cmd = new LocalClient110OptionLotteryCommand(1, 0, 9, 100051112, 0, 65, IsEquipmentLottery: true);
        var after = BookPlan(account, before, cmd, catalog).Assets.Items.Single(r => r.Slot == 9);
        Check.True(after.InstanceId == item.InstanceId && after.Template.TemplateId == 100051198 && after.Attributes.Reinforcement == 0);
        Check.True(after.Attributes.BanTransportStone == restricted && after.Attributes.DisjointRestricted == restricted);
        Check.True(after.Attributes.ExpiresAt == item.Attributes.ExpiresAt && after.Raw119[96] == item.Raw119[96]);
        Check.Bytes(item.Raw119.AsSpan(56, 4).ToArray(), after.Raw119.AsSpan(56, 4).ToArray());
        return Task.CompletedTask;
    }


    private static Task LevelGlow(bool reachCap)
    {
        var account = ReadyAccount();
        var item = MakeEquip(100051112, 0, 9, LocalItemKind.Equipment, 14, 105,
            epic110: new(reachCap ? 1_964_195UL : 1_546_610UL, 101, 102, 103, 104, ExtraFlags: 4));
        var before = MakeAssets(account, 0, item, MakeStack(10343544, 65, 2, 65, 120));
        var cmd = new LocalClient110OptionLotteryCommand(1, 0, 9, 100051112, 0, IsLevelReroll: true);
        var plan = LocalClient110GrowthRules.Plan(account, before, cmd, CrystalCatalog(), 1_700_000_000, 0);
        var options = plan.Assets.Items.Single(r => r.Slot == 9).Attributes.Epic110Options!;
        Check.Equal(reachCap ? 2_808_799UL : 1_964_195UL, options.OptionExp);
        Check.Equal(reachCap ? (byte)5 : (byte)4, options.ExtraFlags);
        return Task.CompletedTask;
    }


    private static Task TransferFilm(bool fused)
    {
        var account = ReadyAccount();
        var target = MakeEquip(100051112, 0, 9, LocalItemKind.Equipment, 14, 105, epic110: new(100));
        var donor = MakeEquip(100051198, 0, 10, LocalItemKind.Equipment, 14, 105,
            fusion: fused ? new LocalAmalgamationState(100230903) { Group = 6 } : null, epic110: new(10_000));
        donor = donor with { Attributes = donor.Attributes with { BanTransportStone = fused } };
        var before = MakeAssets(account, 50_000, target, donor);
        var cmd = new LocalClient110OptionGrowthCommand(1, 0, 9, 100051112, 10, 100051198, 2, 0, 1);
        var after = BookPlan(account, before, cmd, new FakeGrowthCatalog()).Assets;
        var host = after.Items.Single(row => row.Slot == 9);
        Check.True(host.Attributes.Amalgamation == donor.Attributes.Amalgamation && host.Attributes.BanTransportStone == fused);
        Check.Equal(fused, after.Items.Single(row => row.Slot == 10).Attributes.BanTransportStone);
        return Task.CompletedTask;
    }


    private static LocalItemAsset DragonWeapon()
        => MakeEquip(101001067, 0, 9, LocalItemKind.Weapon, 12, 105, bakalOpt0: 1, bakalOpt1: 2, bakalOpt2: 120);

    private static void RollDragon(bool rejected, byte subType, byte kind, ImmutableArray<uint> exclusions)
    {
        var account = ReadyAccount();
        var before = MakeAssets(account, 0, DragonWeapon(), MakeStack(10340761, 121, 2));
        var cmd = new LocalClient110BakalWeaponAutoRollCommand(1, subType, kind, 9, 0, 121, exclusions);
        if (rejected) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, DragonCatalog()));
        else
        {
            var plan = BookPlan(account, before, cmd, DragonCatalog());
            Check.True(!exclusions.Contains((uint)plan.Result.CandidateOption2) && plan.Result.CandidateOption2 != 120);
            Check.Equal(1u, LocalItemRules.All(plan.Assets).Single(r => r.Slot == 121).Count);
        }
    }

    private static Task FlameMode(bool invalid, byte kind = 2)
    {
        RollDragon(invalid || kind != 2, invalid ? (byte)9 : (byte)1, kind, [110]);
        return Task.CompletedTask;
    }


    private static Task FlamePool(bool exhausted)
    {
        RollDragon(exhausted, 1, 2, exhausted ? [110, 181] : [181]);
        return Task.CompletedTask;
    }


    private static async Task FlameSnapshot(bool changed, bool keep = false)
    {
        var store = new InMemoryCommerceStore();
        var catalog = DragonCatalog();
        catalog.BakalRules = catalog.BakalRules! with { OutputWeapons = [101001067, 101001068] };
        var executor = new LocalClient110GrowthExecutor(store, catalog, new SeedOnlyExecutor(), () => 1_700_000_000, () => 7);
        await using var session = new GameSession(8, executor);
        var account = ReadyAccount() with { OwnerGuid = session.Id };
        var weapon = MakeEquip(101001101, 0, 9, LocalItemKind.Weapon, 12, 110,
            fusion: new LocalAmalgamationState(101001067) { Group = 7 }, bakalOpt0: 1, bakalOpt1: 2, bakalOpt2: 120);
        var before = MakeAssets(account, 0, weapon, MakeStack(10340761, 121, 2));
        store.Seed(session.Id, before);
        await session.SubmitAsync(new MistSeedCommand([account, before]));
        var rolled = await session.SubmitAsync(new LocalClient110BakalWeaponFlameRollCommand(1, 0, 9, 121));
        Check.True(rolled.Outcome is LocalClient110GrowthOutcome { StatusKind: LocalClient110GrowthStatus.Succeeded });
        var pending = session.Snapshot.Get<LocalBakalPendingRoll>()!;
        var current = session.Snapshot.Get<LocalAssetsSnapshot>()!;
        if (changed)
        {
            var rows = LocalItemRules.All(current).Select(row => row.InstanceId != weapon.InstanceId ? row :
                keep ? row with { Raw119 = row.Raw119.SetItem(114, 20) } : row with { Attributes = row.Attributes with { Amalgamation = new LocalAmalgamationState(101001068) { Group = 7 } } });
            var replacement = LocalItemRules.WithItems(current, rows);
            store.Seed(session.Id, replacement);
            await session.SubmitAsync(new MistSeedCommand([session.Snapshot.Get<LocalAccountSnapshot>()!, replacement]));
        }
        var cmd = new LocalClient110BakalWeaponFlameApplyCommand(2, 9, 101001101, keep ? (byte)1 : (byte)0);
        var applied = (LocalClient110GrowthOutcome)(await session.SubmitAsync(cmd)).Outcome!;
        Check.Equal(changed ? LocalClient110GrowthStatus.Rejected : LocalClient110GrowthStatus.Succeeded, applied.StatusKind);
        var actual = await store.ReadAssetsAsync(account, default);
        var now = LocalItemRules.All(actual).Single(r => r.Slot == 9);
        Check.Equal(keep || changed ? (byte)120 : pending.CandidateOption2, now.Raw119[116]);
        Check.Equal(keep || changed ? 1 : 2, store.GrowthWrites);
        if (keep) Check.Equal(current.Revision, actual.Revision);
        if (changed) Check.Equal(pending, session.Snapshot.Get<LocalBakalPendingRoll>()!);
        if (!changed)
            Check.True(session.Snapshot.Get<LocalBakalPendingRoll>()?.WeaponInstanceId == Guid.Empty);
    }


    private static Task FlameKeep(bool sameFilm) => FlameSnapshot(!sameFilm, keep: true);


    private static Task FusionSeal(bool sealedItem, bool unidentified = false)
    {
        var account = ReadyAccount();
        var target = MakeEquip(100051198, 0, 9, LocalItemKind.Equipment, 14, 105, ampType: unidentified ? (byte)128 : (byte)0);
        var donor = MakeEquip(100230903, 0, 10, LocalItemKind.Equipment, 14, 105);
        byte binding = sealedItem ? (byte)1 : (byte)0;
        donor = donor with
        {
            Template = donor.Template with { InitialSealed = true, PvfGiftItem = true },
            Attributes = donor.Attributes with { Binding = binding },
            Raw119 = donor.Raw119.SetItem(13, binding)
        };
        var before = MakeAssets(account, 20, target, donor);
        LocalAssetsRules.Validate(before, account);
        var catalog = new FakeGrowthCatalog();
        catalog.Templates[100230903] = donor.Template;
        catalog.FusionRecipes[100230903] = new(6, 100230903, 105, 110, [4], true, false, false, 20, [], 0, []);
        var cmd = new LocalClient110FusionCommand(1, 9, 100051198, 0, 10, 100230903, 0, -1, 0);
        if (sealedItem || unidentified) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, catalog));
        else
        {
            var after = BookPlan(account, before, cmd, catalog).Assets;
            Check.Equal(0L, after.Gold);
            Check.True(after.Items.Single().Attributes.Amalgamation is { Group: 6, SourceTemplateId: 100230903 });
        }
        return Task.CompletedTask;
    }


    private static Task SeparationRecipe(bool changed)
    {
        var account = ReadyAccount();
        var item = MakeEquip(100051198, 0, 9, LocalItemKind.Equipment, 14, 105,
            fusion: new LocalAmalgamationState(100230903) { Group = 6 });
        var before = MakeAssets(account, 0, item);
        var catalog = new FakeGrowthCatalog();
        catalog.FusionRecipes[100230903] = new(changed ? (byte)19 : (byte)6,
            100230903, 105, 110, [4], true, false, changed, 0, [], 0, [], 10344903);
        catalog.Templates[10344903] = StackTemplate(10344903);
        catalog.Templates[100230903] = EquipTemplate(100230903, LocalItemKind.Equipment, 14, 105);
        var cmd = new LocalClient110SeparationCommand(1, 9, 100051198, 0, 0);
        if (changed) Check.Throws<InvalidDataException>(() => BookPlan(account, before, cmd, catalog));
        else
        {
            var after = BookPlan(account, before, cmd, catalog);
            Check.Equal(100230903u, after.Result.ReturnItemId);
            Check.True(after.Assets.Items.Single(r => r.InstanceId == item.InstanceId).Attributes.Amalgamation is null);
        }
        return Task.CompletedTask;
    }


    private static async Task GrowthScene(bool active, bool recovery = false, bool placing = false)
    {
        var store = new InMemoryCommerceStore();
        var executor = new LocalClient110GrowthExecutor(store, DragonCatalog(), new SeedOnlyExecutor(), () => 1_700_000_000, () => 7);
        await using var session = new GameSession(8, executor);
        var account = ReadyAccount() with { OwnerGuid = session.Id };
        var before = MakeAssets(account, 0, DragonWeapon(), MakeStack(10327283, 121, 50));
        store.Seed(session.Id, before);
        var run = new LocalDungeonState(session.Id, active ? account.Epoch : account.Epoch - 1,
            1, LocalDungeonPhase.Ready, 1, []);
        var channel = new LocalChannelState(LocalChannelKind.Town, true) { PendingPlacement = placing };
        var returning = recovery ? new LocalTownRecovery(session.Id, account.Epoch, 1, Guid.NewGuid()) : LocalTownRecovery.Empty;
        await session.SubmitAsync(new MistSeedCommand([account, before, run, channel, returning]));
        var cmd = new LocalClient110BakalWeaponOptionChangeCommand(1, 9, 101001067, 0, 0, 20);
        var result = (LocalClient110GrowthOutcome)(await session.SubmitAsync(cmd)).Outcome!;
        if (active || recovery || placing)
        {
            Check.Equal(LocalClient110GrowthStatus.Rejected, result.StatusKind);
            Check.Equal(0, store.GrowthWrites);
            Check.True(LocalItemRules.SameAssets(before, await store.ReadAssetsAsync(account, default)));
        }
        else
        {
            Check.Equal(1, store.GrowthWrites);
            Check.Equal((byte)20, LocalItemRules.All(result.Assets!).Single().Raw119[114]);
        }
    }


    private static RouteContext GrowthContext(GameSession session, List<WirePacket> sent)
        => new(session, (raw, _) =>
        {
            sent.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };

    private static async Task CarveProjection(bool worn)
    {
        var store = new InMemoryCommerceStore();
        var executor = new LocalClient110GrowthExecutor(store, new FakeGrowthCatalog(), new SeedOnlyExecutor(), () => 1_700_000_000, () => 7);
        await using var session = new GameSession(8, executor);
        var donor = MakeEquip(100050882, worn ? (byte)3 : (byte)0, worn ? (ushort)14 : (ushort)9,
            LocalItemKind.Equipment, 14, 100, reinforce: 11);
        var account = (worn ? ReadyAccount(donor) : ReadyAccount()) with { OwnerGuid = session.Id };
        var stats = new LocalCharacterStats(new Dictionary<string, long>
        {
            ["hp_max"] = 50000, ["mp_max"] = 50000, ["strength"] = 500, ["vitality"] = 400, ["intelligence"] = 350, ["spirit"] = 300,
            ["fire_resistance"] = 0, ["water_resistance"] = 0, ["dark_resistance"] = 0, ["light_resistance"] = 0,
            ["inventory_limit"] = 50000, ["hp_regen_speed"] = 10, ["mp_regen_speed"] = 10,
            ["move_speed"] = 1000, ["attack_speed"] = 1000, ["cast_speed"] = 1000, ["hit_recovery"] = 500, ["jump_power"] = 100, ["weight"] = 1000
        }.ToImmutableDictionary());
        var hero = account.Selected! with { Stats = stats };
        account = account with { Selected = hero, Characters = [hero] };
        var before = MakeAssets(account, 25_000, donor, MakeEquip(100051198, 0, 10, LocalItemKind.Equipment, 14, 105));
        store.Seed(session.Id, before);
        await session.SubmitAsync(new MistSeedCommand([account, before]));
        var sent = new List<WirePacket>();
        var body = new PacketWriter(26).U8(0).U16(donor.Slot).U32(100050882).U16(10).U32(100051198)
            .U8(1).U8(0).U8(0).I32(0).U8(donor.Location).U8(0).I32(-1).Bytes();
        await Client110GrowthModule.BuildCommandHandlers()[1721].HandleAsync(
            new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, 1721, 1, false, body, body),
            GrowthContext(session, sent), default);
        Check.Equal(1, store.GrowthWrites);
        Check.True(sent.Last() is { Class: 1, Opcode: 1721, Body.Length: 9 });
        foreach (ushort notice in new ushort[] { 2, 2265, 2432 })
            Check.Equal(worn ? 1 : 0, sent.Count(p => p.Class == 0 && p.Opcode == notice));
    }

}

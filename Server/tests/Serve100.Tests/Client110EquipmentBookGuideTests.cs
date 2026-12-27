using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static class Client110EquipmentBookGuideTests
{
    internal static async Task Inheritance(string pvf, string profile)
    {
        const ushort id = 21352;
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalQuestCatalog(provider);
        catalog.Prepare([id]);
        var guide = catalog.Get(id)!;
        Check.True(guide.AccountShared && LocalGrowthGuideEquipmentRules.Supports(guide));
        Check.False(LocalQuestsRules.ClientActionCanSelfConfirm(guide));
        var items = new LocalPvfItemTemplates(provider);
        var book = new Client110GrowthCatalog(provider, items);
        var shirt = book.CustomEquipmentLotteryCandidates().Select(book.PrepareEquipmentTemplate)
            .First(row => row is { WornSlot: 14, MinimumLevel: 105, InitialSealed: false })!;
        uint template = shirt.TemplateId;
        var craft = new LocalEquipmentCraftCatalog(provider);
        craft.Prepare([template]);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(catalog: catalog);
        var hero = LocalQuestsRules.SyncGrowthGuideActive(f.Account.Selected! with { Level = 110 }, catalog);
        var old = hero.Gameplay.Quests;
        var callback = old.Active[id] with { Remaining = [0], Receipts = ["client-action:0"] };
        await f.Save(hero with { Gameplay = hero.Gameplay with
            { Quests = old with { Active = old.Active.SetItem(id, callback) } } });
        var grant = LocalGiftBoxRules.Grant(shirt, 1, DateTimeOffset.UtcNow);
        var donor = grant with { Attributes = grant.Attributes with { Reinforcement = 8 },
            Raw119 = grant.Raw119.SetItem(10, 8) };
        var seed = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], [donor, grant],
            new(Gold: 50_000L - f.Assets.Gold));
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seed, default))
            write.Commit();
        await f.Reconnect(Guid.NewGuid());
        var progression = new LocalProgressionCatalog(provider);
        progression.Prepare([hero.Job]);
        var claims = new LocalQuestsExecutor(f.AssetsStore, catalog, progression, items.Get, new FoundationExecutor());
        var executor = new LocalEquipmentCraftExecutor(f.AssetsStore, craft, items, new FoundationExecutor(), quests: catalog);
        uint Remaining() => LocalQuestsRules.Remaining(f.Account.Selected!, f.Assets, guide, catalog);
        async Task Claim(LocalGameplayStatus expected, bool commit = false)
        {
            var effect = await claims.ExecuteAsync(new LocalQuestCompleteCommand(id), f.Context(), default);
            using var write = effect.Prepared;
            var result = (LocalGameplayOutcome)(write?.Success ?? effect).Outcome!;
            Check.True(result.Result == expected, $"Q{id} {result.Result} {result.Reason}");
            Check.Equal(commit, write is not null);
            if (commit) Check.True(write!.Commit() is null);
        }
        Check.Equal(1u, Remaining());
        Check.Throws<InvalidDataException>(() => LocalQuestsRules.Trigger(f.Account.Selected!, f.Assets, guide, 0, 1, catalog));
        await Claim(LocalGameplayStatus.Rejected);
        var pair = LocalItemRules.All(f.Assets).Where(i => i.Template.TemplateId == template).ToArray();
        var source = pair.Single(i => i.Attributes.Reinforcement == 8);
        var target = pair.Single(i => i.Attributes.Reinforcement == 0);
        var request = new LocalEquipmentCraftCommand(1, LocalEquipmentCraftMethod.Inheritance, 0, target.Slot, template,
            SourceList: 0, SourceSlot: source.Slot) { MaterialTemplateId = template, PortableTemplateId = -1, CostOptionId = 0 };
        var planned = LocalEquipmentCraftRules.Plan(f.Account, f.Assets, request, craft, items, 0);
        Check.False(LocalQuestsRules.MatchesCraftGuide(guide, request with { CostOptionId = null }));
        Check.False(LocalQuestsRules.MatchesCraftGuide(guide, request with { Method = LocalEquipmentCraftMethod.Enchant }));
        foreach (var invalid in new[] { f.Assets, planned.Assets with { Gold = f.Assets.Gold } })
            await Check.ThrowsAsync<InvalidDataException>(async () =>
            {
                using var wrong = await f.AssetsStore.PrepareEquipmentCraftGuideAsync(f.Account, f.Assets,
                    invalid, craft, items, guide, null, default);
            });
        var rejected = await executor.ExecuteAsync(request with { SourceSlot = target.Slot }, f.Context(), default);
        Check.True(rejected.Prepared is null && rejected.Outcome is LocalEquipmentCraftOutcome { Result: null });
        foreach (bool commit in new[] { false, true })
        {
            var effect = await executor.ExecuteAsync(request, f.Context(), default);
            using (var write = effect.Prepared)
            {
                var result = (LocalEquipmentCraftOutcome)(write?.Success ?? effect).Outcome!;
                Check.True(result.Result is { Succeeded: true }, result.Reason ?? "Expected C1722 success");
                if (commit) Check.True(write!.Commit() is null);
            }
            await f.Reconnect(Guid.NewGuid());
            Check.Equal(commit ? 0u : 1u, Remaining());
            Check.Equal(commit ? 25_000L : 50_000L, f.Assets.Gold);
            var received = LocalItemRules.All(f.Assets).Single(i => i.InstanceId == target.InstanceId);
            Check.Equal(commit ? (byte)8 : (byte)0, received.Attributes.Reinforcement);
            if (!commit) await Claim(LocalGameplayStatus.Rejected);
        }
        await Claim(LocalGameplayStatus.Completed, commit: true);
        await f.Reconnect(Guid.NewGuid());
        Check.True(f.Account.Adventure.AccountClearedQuests.Contains(id));
        Check.False(LocalQuestsRules.SyncGrowthGuideActive(f.Account.Selected!, catalog).Gameplay.Quests.Active.ContainsKey(id));
        await Claim(LocalGameplayStatus.Completed);
        Check.Equal(50_000L, f.Assets.Gold);
    }

    internal static async Task CustomOption(string pvf, string profile)
    {
        const ushort id = 21346;
        const uint reward = 10349194;
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalQuestCatalog(provider);
        catalog.Prepare([id]);
        var guide = catalog.Get(id)!;
        Check.True(guide.AccountShared && LocalGrowthGuideEquipmentRules.Supports(guide));
        Check.False(LocalQuestsRules.ClientActionCanSelfConfirm(guide));
        var items = new LocalPvfItemTemplates(provider);
        items.Prepare([reward]);
        var book = new Client110GrowthCatalog(provider, items);
        var shirt = book.CustomEquipmentLotteryCandidates().Select(book.PrepareEquipmentTemplate)
            .First(row => row is { WornSlot: 14, MinimumLevel: 105 })!;
        uint template = shirt.TemplateId;
        var pool = book.ValidCustomOptions(template, 14);
        var now = DateTimeOffset.UtcNow;
        LocalAssetGrant Grant(int start)
        {
            var grant = LocalGiftBoxRules.Grant(shirt, 1, now);
            var options = new LocalEpic110OptionState(120000, pool[start], pool[start+1], pool[start+2], pool[start+3]);
            return grant with { Attributes = grant.Attributes with { Epic110Options = options } };
        }
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(catalog: catalog);
        var hero = LocalQuestsRules.SyncGrowthGuideActive(f.Account.Selected! with { Level = 110 }, catalog);
        Check.Equal(1u, LocalQuestsRules.Remaining(hero, f.Assets, guide, catalog));
        var old = hero.Gameplay.Quests;
        var callback = old.Active[id] with { Remaining = [0], Receipts = ["client-action:0"] };
        var stock = LocalCustomOptionCollectionRules.AddOptions(hero.Gameplay, 14, [pool[0]]);
        await f.Save(hero with { Gameplay = stock with { Quests = old with { Active = old.Active.SetItem(id, callback) } } });
        var seed = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], [Grant(0), Grant(4)],
            new(Gold: 2_000_000L - f.Assets.Gold));
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seed, default))
            write.Commit();
        await f.Reconnect(Guid.NewGuid());
        var progression = new LocalProgressionCatalog(provider);
        progression.Prepare([hero.Job]);
        var quest = new LocalQuestsExecutor(f.AssetsStore, catalog, progression, items.Get, new FoundationExecutor());
        var growth = new LocalClient110GrowthExecutor(f.AssetsStore, book, new FoundationExecutor());
        uint Remaining(LocalGameplayProfile state) =>
            LocalQuestsRules.Remaining(f.Account.Selected! with { Gameplay = state }, f.Assets, guide, catalog);
        async Task Claim(LocalGameplayStatus expected, bool commit = false)
        {
            var effect = await quest.ExecuteAsync(new LocalQuestCompleteCommand(id), f.Context(), default);
            using var write = effect.Prepared;
            var result = (LocalGameplayOutcome)(write?.Success ?? effect).Outcome!;
            Check.True(result.Result == expected, $"Q{id} {result.Result} {result.Reason}");
            Check.Equal(commit, write is not null);
            if (commit) Check.True(write!.Commit() is null);
        }
        var before = f.Account.Selected!.Gameplay;
        Check.Equal(1u, Remaining(before));
        Check.Throws<InvalidDataException>(() => LocalQuestsRules.Trigger(f.Account.Selected!, f.Assets, guide, 0, 1, catalog));
        await Claim(LocalGameplayStatus.Rejected);
        var pair = LocalItemRules.All(f.Assets).Where(i => i.Template.TemplateId == template).ToArray();
        var source = pair.Single(i => i.Attributes.Epic110Options!.Option0 == pool[0]);
        var target = pair.Single(i => i.InstanceId != source.InstanceId);
        var full = before;
        foreach (var option in pool.Take(4))
            full = full with { CustomOptionCollection = full.CustomOptionCollection.SetItem(
                LocalCustomOptionCollectionRules.Key(14, option), LocalCustomOptionCollectionRules.MaxOptionCount) };
        Check.Equal(1u, Remaining(LocalCustomOptionCollectionRules.CollectFromCustomEquipment(full, source, book)));
        Check.Equal(0u, Remaining(LocalCustomOptionCollectionRules.CollectFromCustomEquipment(before, source, book)));
        LocalGameplayProfile Plan(SessionCommand request) =>
            LocalClient110GrowthRules.Plan(f.Account, f.Assets, request, book, now.ToUnixTimeSeconds(), 7).Character.Gameplay;
        var feed = new LocalClient110OptionGrowthCommand(1, 0, target.Slot, template, source.Slot, template, 0, 0, 0);
        Check.Equal(0u, Remaining(Plan(feed)));
        Check.Equal(1u, Remaining(Plan(feed with { GrowType = 2, IsPerfectOrTransfer = 1 })));
        var send = new LocalClient110OptionTransmitCommand(2, 0, target.Slot, template, 0, source.Slot, template, 0, 0, 0);
        var sent = Plan(send);
        Check.Equal(0u, Remaining(sent));
        Check.Equal(1u, LocalCustomOptionCollectionRules.GetCount(sent, 14, pool[0]));
        Check.Equal(1u, Remaining(Plan(send with { DictionaryOptionId = pool[0] })));
        var extract = new LocalClient110CollectionExtractCommand(3, template, source.Slot);
        foreach (bool commit in new[] { false, true })
        {
            var effect = await growth.ExecuteAsync(extract, f.Context(), default);
            using (var write = effect.Prepared)
            {
                Check.True(write is not null);
                if (commit) Check.True(write!.Commit() is null);
            }
            await f.Reconnect(Guid.NewGuid());
            var loaded = f.Account.Selected!.Gameplay;
            Check.Equal(commit ? 0u : 1u, Remaining(loaded));
            Check.Equal(commit ? 2u : 1u, LocalCustomOptionCollectionRules.GetCount(loaded, 14, pool[0]));
            Check.Equal(!commit, LocalItemRules.All(f.Assets).Any(i => i.InstanceId == source.InstanceId));
            if (!commit) await Claim(LocalGameplayStatus.Rejected);
        }
        await Claim(LocalGameplayStatus.Completed, commit: true);
        await f.Reconnect(Guid.NewGuid());
        Check.True(f.Account.Adventure.AccountClearedQuests.Contains(id));
        var cleared = LocalQuestsRules.SyncGrowthGuideActive(f.Account.Selected!, catalog);
        Check.False(cleared.Gameplay.Quests.Active.ContainsKey(id));
        Check.True(cleared.Gameplay.Quests.Cleared.ContainsKey(id));
        await Claim(LocalGameplayStatus.Completed);
        Check.Equal(1L, LocalItemRules.All(f.Assets).Where(i => i.Template.TemplateId == reward).Sum(i => (long)i.Count));
    }

    internal static async Task MistGear(string pvf, string profile)
    {
        const ushort id = 21405;
        const uint material = 10342938, reward = 10349195;
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalQuestCatalog(provider);
        catalog.Prepare([id]);
        var guide = catalog.Get(id)!;
        var items = new LocalPvfItemTemplates(provider);
        items.Prepare([material, reward]);
        var book = new Client110GrowthCatalog(provider, items);
        var shirt = book.CustomEquipmentLotteryCandidates().Select(book.PrepareEquipmentTemplate)
            .First(row => row is { WornSlot: 14, MinimumLevel: 105, InitialSealed: false })!;
        var pool = book.ValidCustomOptions(shirt.TemplateId, 14);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(catalog: catalog);
        var hero = LocalQuestsRules.SyncGrowthGuideActive(f.Account.Selected! with { Level = 110 }, catalog);
        var progression = new LocalProgressionCatalog(provider);
        progression.Prepare([hero.Job]);
        var claims = new LocalQuestsExecutor(f.AssetsStore, catalog, progression, items.Get, new FoundationExecutor());
        var growth = new LocalClient110GrowthExecutor(f.AssetsStore, book, new FoundationExecutor());
        async Task Claim(LocalGameplayStatus expected, bool commit = false)
        {
            var effect = await claims.ExecuteAsync(new LocalQuestCompleteCommand(id), f.Context(), default);
            using var write = effect.Prepared;
            var result = (LocalGameplayOutcome)(write?.Success ?? effect).Outcome!;
            Check.True(result.Result == expected, $"Q{id} expected {expected}, got {result.Result} {result.Reason}");
            Check.Equal(commit, write is not null);
            if (commit) Check.True(write!.Commit() is null);
        }
        async Task Exchange(LocalClient110MistGearExchangeCommand request, bool commit)
        {
            var effect = await growth.ExecuteAsync(request, f.Context(), default);
            using (var write = effect.Prepared)
            {
                var result = (LocalClient110GrowthOutcome)(write?.Success ?? effect).Outcome!;
                Check.True(result.StatusKind == LocalClient110GrowthStatus.Succeeded, result.Reason ?? "Expected C1561 success");
                if (commit) Check.True(write!.Commit() is null);
            }
            await f.Reconnect(Guid.NewGuid());
        }
        Check.Equal(1u, LocalQuestsRules.Remaining(hero, f.Assets, guide, catalog));
        var old = hero.Gameplay.Quests;
        var callback = old.Active[id] with { Remaining = [0], Receipts = ["client-action:0"] };
        var stock = LocalCustomOptionCollectionRules.AddOptions(hero.Gameplay, 14, pool.Take(5).Concat(pool.Take(4)));
        await f.Save(hero with { Gameplay = stock with { Quests = old with { Active = old.Active.SetItem(id, callback) } } });
        var grant = LocalGiftBoxRules.Grant(items.Get(material)!, 1, DateTimeOffset.UtcNow);
        var seed = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], [grant], new());
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seed, default))
            write.Commit();
        await f.Reconnect(Guid.NewGuid());
        await Claim(LocalGameplayStatus.Rejected);
        Check.Throws<InvalidDataException>(() => LocalQuestsRules.Trigger(f.Account.Selected!, f.Assets, guide, 0, 1, catalog));
        var raw = LocalItemRules.All(f.Assets).Single(row => row.Template.TemplateId == material);
        var create = new LocalClient110MistGearExchangeCommand(1, raw.Slot, material, raw.Location,
            shirt.TemplateId, 10, pool[0], pool[1], pool[2], pool[3], 1);
        await Exchange(create, commit: true);
        await Claim(LocalGameplayStatus.Rejected);
        var gear = LocalItemRules.All(f.Assets).Single(row => row.Template.TemplateId == shirt.TemplateId);
        Check.True(LocalMistGearRules.IsPureMistGear(gear));
        var change = create with { Sequence = 2, SourceSlot = gear.Slot, SourceItemId = shirt.TemplateId, SourceList = gear.Location };
        var rejected = await growth.ExecuteAsync(change, f.Context(), default);
        Check.True(rejected.Prepared is null && rejected.Outcome is LocalClient110GrowthOutcome { StatusKind: LocalClient110GrowthStatus.Rejected });
        var swapped = LocalClient110GrowthRules.Plan(f.Account, f.Assets, change with { Option0 = pool[1], Option1 = pool[0] },
            book, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 7);
        Check.Equal(1u, LocalQuestsRules.Remaining(swapped.Character, swapped.Assets, guide, catalog));
        foreach (bool commit in new[] { false, true })
        {
            await Exchange(change with { Option3 = pool[4] }, commit);
            var current = LocalItemRules.All(f.Assets).Single(row => row.InstanceId == gear.InstanceId);
            Check.Equal(commit ? pool[4] : pool[3], current.Attributes.Epic110Options!.Option3);
            Check.Equal(commit ? 0u : 1u, LocalCustomOptionCollectionRules.GetCount(f.Account.Selected!.Gameplay, 14, pool[4]));
            Check.Equal(commit ? 0u : 1u, LocalQuestsRules.Remaining(f.Account.Selected!, f.Assets, guide, catalog));
            if (!commit) await Claim(LocalGameplayStatus.Rejected);
        }
        await Claim(LocalGameplayStatus.Completed, commit: true);
        await f.Reconnect(Guid.NewGuid());
        Check.True(f.Account.Adventure.AccountClearedQuests.Contains(id));
        Check.False(LocalQuestsRules.SyncGrowthGuideActive(f.Account.Selected!, catalog).Gameplay.Quests.Active.ContainsKey(id));
        await Claim(LocalGameplayStatus.Completed);
        Check.Equal(1L, LocalItemRules.All(f.Assets).Where(i => i.Template.TemplateId == reward).Sum(i => (long)i.Count));
    }

    internal static async Task Settlement(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalQuestCatalog(provider);
        ushort[] ids = [21391, 21392, 21395];
        catalog.Prepare(ids);
        var guides = ids.Select(id => catalog.Get(id)!).ToArray();
        var book = new Client110GrowthCatalog(provider, items);
        var rules = book.GetBakalWeaponRules()!;
        var seon = book.FindSeonUpgrade(100051198)!;
        Check.True(rules.ChangeOptionMaterials.Any(m => m.MaterialId == 10337789));
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(catalog: catalog);
        var hero = LocalQuestsRules.SyncGrowthGuideActive(f.Account.Selected! with { Level = 110 }, catalog);
        foreach (var guide in guides)
        {
            Check.True(guide.AccountShared && LocalGrowthGuideEquipmentRules.Supports(guide));
            Check.False(LocalQuestsRules.ClientActionCanSelfConfirm(guide));
            Check.Equal(1u, LocalQuestsRules.Remaining(hero, f.Assets, guide, catalog));
            Check.Throws<InvalidDataException>(() => LocalQuestsRules.Trigger(hero, f.Assets, guide, 0, 1, catalog));
        }

        // Two legacy callbacks and a newly accepted objective must all require
        // their own equipment operation. Allocated specificity points do not count.
        var active = hero.Gameplay.Quests.Active;
        foreach (ushort id in new ushort[] { 21391, 21392 })
            active = active.SetItem(id, active[id] with { Remaining = [0], Receipts = ["client-action:0"] });
        hero = hero with { Gameplay = hero.Gameplay with
        {
            Quests = hero.Gameplay.Quests with { Active = active },
            EquipmentSpecificity = new(1, 1, 0, 0, 0, 0)
        } };
        await f.Save(hero);
        var progression = new LocalProgressionCatalog(provider);
        progression.Prepare([hero.Job]);
        var quest = new LocalQuestsExecutor(f.AssetsStore, catalog, progression, items.Get, new FoundationExecutor());
        var growth = new LocalClient110GrowthExecutor(f.AssetsStore, book, new FoundationExecutor());
        var now = DateTimeOffset.UtcNow;
        LocalAssetGrant Equipment(uint id) => LocalGiftBoxRules.Grant(book.PrepareEquipmentTemplate(id)!, 1, now);
        var shirt = Equipment(seon.SourceTemplateId);
        var materials = rules.CraftMaterials.Concat(rules.ChangeOptionMaterials).Concat(seon.Materials)
            .GroupBy(row => row.MaterialId).ToDictionary(group => group.Key, group => (uint)group.Sum(m => (long)m.Count));
        items.Prepare(materials.Keys.Append(10349193u));
        var grants = materials.Select(pair => LocalGiftBoxRules.Grant(items.Get(pair.Key)!, pair.Value, now))
            .Concat([Equipment(101001062), Equipment(101001061), Equipment(101001063), shirt with
            {
                Attributes = shirt.Attributes with { Epic110Options = new() { OptionExp = seon.RequiredOptionExp } }
            }]).ToImmutableArray();
        var seed = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], grants, new(Gold: seon.GoldCost - f.Assets.Gold));
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seed, default))
            write.Commit();
        await f.Reconnect(Guid.NewGuid());

        LocalItemAsset Item(uint id) => LocalItemRules.All(f.Assets).Single(row => row.Template.TemplateId == id);
        long Count(uint id) => LocalItemRules.All(f.Assets).Where(row => row.Template.TemplateId == id).Sum(row => (long)row.Count);
        void Expect(params uint[] remaining)
        {
            for (int i = 0; i < guides.Length; i++)
            {
                var guide = guides[i];
                var selected = f.Account.Selected!;
                Check.Equal(remaining[i], LocalQuestsRules.Remaining(selected, f.Assets, guide, catalog));
                if (remaining[i] == 0)
                    Check.True(ReferenceEquals(selected, LocalQuestsRules.Trigger(selected, f.Assets, guide, 0, 1, catalog)));
                else
                    Check.Throws<InvalidDataException>(() => LocalQuestsRules.Trigger(selected, f.Assets, guide, 0, 1, catalog));
            }
        }
        async Task Claim(ushort id, LocalGameplayStatus expected, bool commit = false)
        {
            var effect = await quest.ExecuteAsync(new LocalQuestCompleteCommand(id), f.Context(), default);
            using var write = effect.Prepared;
            var outcome = (LocalGameplayOutcome)(write?.Success ?? effect).Outcome!;
            Check.True(outcome.Result == expected, $"Q{id} {outcome.Result} {outcome.Reason}");
            Check.Equal(commit, write is not null);
            if (commit)
            {
                Check.True(write!.Commit() is null);
                await f.Reconnect(Guid.NewGuid());
            }
        }
        async Task Apply(SessionCommand command, bool valid = true, bool rollback = false)
        {
            var before = f.Assets;
            var effect = await growth.ExecuteAsync(command, f.Context(), default);
            using (var write = effect.Prepared)
            {
                var outcome = (LocalClient110GrowthOutcome)(write?.Success ?? effect).Outcome!;
                var expected = valid ? LocalClient110GrowthStatus.Succeeded : LocalClient110GrowthStatus.Rejected;
                Check.True(outcome.StatusKind == expected, $"{command.GetType().Name} {outcome.Status} {outcome.Reason}");
                Check.Equal(valid, write is not null);
                if (valid && !rollback) Check.True(write!.Commit() is null);
            }
            await f.Reconnect(Guid.NewGuid());
            if (!valid || rollback) Check.True(LocalItemRules.SameAssets(before, f.Assets));
        }

        Expect(1, 1, 1);
        foreach (ushort id in ids) await Claim(id, LocalGameplayStatus.Rejected);
        var craft = new LocalClient110BakalWeaponCraftCommand(1, Item(101001062).Slot, Item(101001061).Slot,
            Item(101001063).Slot, Item(10327283).Slot, Item(10309021).Slot, Item(10337789).Slot, 1);
        await Apply(craft with { WeaponSlot1 = craft.WeaponSlot0 }, valid: false);
        await Apply(craft, rollback: true);
        Expect(1, 1, 1);
        await Apply(craft);
        Expect(0, 1, 1);
        var dragon = Item(rules.OutputByKey[1]);
        var change = new LocalClient110BakalWeaponOptionChangeCommand(2, dragon.Slot, dragon.Template.TemplateId,
            dragon.Location, 0, dragon.Raw119[114]);
        await Apply(change, valid: false);
        change = change with { NewOptionId = rules.NormalOptionPool.First(id => id != dragon.Raw119[114] && id != dragon.Raw119[115]) };
        await Apply(change, rollback: true);
        Expect(0, 1, 1);
        await Apply(change);
        Check.Equal(change.NewOptionId, Item(dragon.Template.TemplateId).Raw119[114]);
        Expect(0, 0, 1);
        var upgrade = new LocalClient110SeonUpgradeCommand(3, 0, Item(seon.SourceTemplateId).Slot);
        await Apply(upgrade, rollback: true);
        Expect(0, 0, 1);
        await Apply(upgrade);
        Expect(0, 0, 0);
        Check.Equal(upgrade.TargetSlot, Item(seon.TargetTemplateId).Slot);
        Check.Equal(0L, f.Assets.Gold);
        foreach (uint material in materials.Keys) Check.Equal(0L, Count(material));
        foreach (ushort id in ids)
        {
            await Claim(id, LocalGameplayStatus.Completed, commit: true);
            await Claim(id, LocalGameplayStatus.Completed);
            Check.True(f.Account.Adventure.AccountClearedQuests.Contains(id));
        }
        Check.Equal(2L, Count(10349193));
        Check.Equal(100L, Count(10327283));
        var current = LocalQuestsRules.SyncGrowthGuideActive(f.Account.Selected!, catalog);
        Check.True(ids.All(id => !current.Gameplay.Quests.Active.ContainsKey(id) && current.Gameplay.Quests.Cleared.ContainsKey(id)));
    }
}

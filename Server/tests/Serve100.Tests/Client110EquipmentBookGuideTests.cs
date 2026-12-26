using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static class Client110EquipmentBookGuideTests
{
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

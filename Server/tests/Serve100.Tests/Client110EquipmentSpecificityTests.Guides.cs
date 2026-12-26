using System.Collections.Immutable;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

public static partial class Client110EquipmentSpecificityTests
{
    private static async Task AllocationGuides(string path, string profile)
    {
        using var provider = new PvfResourceProvider(path, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var quests = new LocalQuestCatalog(provider);
        ushort[] ids = [21396, 21410, 21411];
        quests.Prepare(ids);
        var objectives = ids.Select(id => quests.Get(id)!).ToArray();
        var growth = new SpecificityTestCatalog(Client110EquipmentSpecificityTable.Default);
        ulong exp = growth.ExpForLevel(40, isSeon110: true);
        var (owner, assets) = BuildTownSessionState(Guid.NewGuid(),
            [MakeEquipment(3, 14, 100051112, 14, 110, exp), MakeEquipment(3, 15, 100151112, 15, 110, exp),
             MakeEquipment(3, 16, 100101112, 16, 110, exp), MakeEquipment(3, 17, 100251112, 17, 110, exp),
             MakeEquipment(3, 18, 100201112, 18, 110, exp), MakeEquipment(3, 19, 100301112, 19, 110, exp)]);
        var fresh = LocalQuestsRules.SyncGrowthGuideActive(owner.Selected!, quests);
        Check.Equal((byte)3, LocalEquipmentSpecificityRules.BuildSnapshot(fresh, assets, growth).UnlockedPoints);
        foreach (var q in objectives)
        {
            Check.True(fresh.Gameplay.Quests.Active.ContainsKey(q.Id));
            Check.False(LocalQuestsRules.ClientActionCanSelfConfirm(q));
            Check.True(LocalQuestsRules.Rewards(fresh, q) is [{ Template: 10327283, Count: 500 }]);
        }
        LocalAccountSnapshot Account(LocalCharacter hero) => owner with { Selected = hero, Characters = [hero] };
        LocalCharacter Save(LocalCharacter hero, byte count)
        {
            var cmd = new LocalClient110EquipmentSpecificitySaveCommand(1, 1, count,
                count >= 1 ? 1u : 0, count >= 2 ? 13u : 0, count >= 3 ? 5u : 0, count >= 4 ? 17u : 0, 0, 0);
            var account = Account(hero);
            var plan = LocalClient110GrowthRules.Plan(account, assets, cmd, growth, 1_800_000_000, 42);
            LocalClient110GrowthRules.ValidatePlan(account, assets, plan);
            return plan.Character;
        }
        void Expect(LocalCharacter hero, int points)
        {
            for (int i = 0; i < objectives.Length; i++)
            {
                var q = objectives[i];
                Check.Equal(i < points ? 0u : 1u, LocalQuestsRules.Remaining(hero, assets, q, quests));
                if (i >= points)
                    Check.Throws<InvalidDataException>(() => LocalQuestsRules.Trigger(hero, assets, q, 0, 1, quests));
                else
                {
                    var confirmed = LocalQuestsRules.Trigger(hero, assets, q, 0, 1, quests);
                    Check.True(ReferenceEquals(confirmed, LocalQuestsRules.Trigger(confirmed, assets, q, 0, 1, quests)));
                }
            }
        }

        Expect(fresh, 0);
        Check.Throws<InvalidDataException>(() => Save(fresh, 4));
        var old = fresh.Gameplay.Quests.Active.ToImmutableDictionary(p => p.Key,
            p => p.Value with { Remaining = [0], Receipts = ["client-action:0"] });
        var legacy = fresh with { Gameplay = fresh.Gameplay with { Quests = fresh.Gameplay.Quests with { Active = old } } };
        Expect(legacy, 0);
        var saved = legacy with { Gameplay = legacy.Gameplay with { EquipmentSpecificity = new(1, 1, 13, 0, 0, 0) } };
        Expect(saved, 2);
        Expect(Save(saved, 0), 2);
        var one = Save(fresh, 1);
        Expect(one, 1);
        var two = Save(one, 2);
        Expect(two, 2);
        Expect(Save(Save(two, 0), 1), 2);
        var reset = Save(Save(fresh, 3), 0);
        var reloaded = reset with { Gameplay = JsonSerializer.Deserialize<LocalGameplayProfile>(JsonSerializer.Serialize(reset.Gameplay))! };
        Check.True(reloaded.Gameplay.EquipmentSpecificity is null);
        Expect(reloaded, 3);

        var store = new Client110BakalRaidTests.InMemoryBakalMailStore();
        var beryl = new LocalItemTemplate(10327283, LocalItemKind.Stackable, 121, 176, ushort.MaxValue, 10000, 0, 1, ushort.MaxValue, HashA);
        var executor = new LocalQuestsExecutor(store, quests, new LocalProgressionCatalog(provider),
            id => id == beryl.TemplateId ? beryl : null, new FoundationExecutor());
        async Task Claim(ushort id, LocalGameplayStatus expected, bool commit)
        {
            var context = new CommandContext(owner.OwnerGuid, new(true, 0, null,
                new IModuleState[] { store.Account, store.CurrentAssets }.ToImmutableDictionary(s => s.GetType())));
            var effect = await executor.ExecuteAsync(new LocalQuestCompleteCommand(id), context, default);
            using var write = effect.Prepared;
            var result = (LocalGameplayOutcome)(write?.Success.Outcome ?? effect.Outcome)!;
            Check.True(result.Result == expected, $"Q{id} expected {expected}, got {result.Result} {result.Reason}");
            Check.Equal(commit, write is not null);
            if (commit) Check.True(write!.Commit() is null);
        }
        store.Seed(Account(legacy), assets);
        foreach (ushort id in ids) await Claim(id, LocalGameplayStatus.Rejected, false);
        store.Seed(Account(reloaded), assets);
        foreach (ushort id in ids)
        {
            await Claim(id, LocalGameplayStatus.Completed, true);
            await Claim(id, LocalGameplayStatus.Completed, false);
        }
        Check.Equal(1500u, store.CurrentAssets.Items.Single(i => i.Template.TemplateId == beryl.TemplateId).Count);
        var claimed = LocalQuestsRules.SyncGrowthGuideActive(store.Account.Selected!, quests);
        Check.True(ids.All(id => claimed.Gameplay.Quests.Cleared.ContainsKey(id) && !claimed.Gameplay.Quests.Active.ContainsKey(id)));
    }
}

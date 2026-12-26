using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

public static partial class Client110BakalRaidTests
{
    private static async Task BakalQuestSettlement(string pvf, string profile)
    {
        using var resources = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalQuestCatalog(resources);
        ushort[] ids = [21064, 21065, 21066, 21067, 21068, 21069, 21390];
        catalog.Prepare(ids);
        var items = new LocalPvfItemTemplates(resources);
        items.Prepare([10336284]);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql(catalog: catalog);
        var hero = f.Account.Selected!;
        var now = DateTimeOffset.UtcNow.AddMinutes(-5);
        var quests = ids.Select(id => catalog.Get(id)!).ToArray();
        foreach (var q in quests)
        {
            Check.True(LocalBakalQuestRules.Tracks(q));
            var stale = new LocalActiveQuest(q.Hash, [0], ["ordinary-clear"]);
            Check.True(LocalBakalQuestRules.Legacy(q, stale));
            Check.Throws<InvalidDataException>(() => LocalQuestsRules.ValidateActive(q, stale));
        }
        items.Prepare(quests.Select(q => q.Rewards.Single().Template).ToArray());
        var progression = new LocalProgressionCatalog(resources);
        progression.Prepare([hero.Job]);
        var awards = new LocalQuestsExecutor(f.AssetsStore, catalog, progression, items.Get, new SeedExecutor());
        async Task Claim(ushort id, LocalGameplayStatus expectedResult)
        {
            var context = new CommandContext(f.Account.OwnerGuid, new(true, 0, null,
                new IModuleState[] { f.Account, f.Assets }.ToImmutableDictionary(s => s.GetType())));
            var result = await awards.ExecuteAsync(new LocalQuestCompleteCommand(id), context, default);
            using var transaction = result.Prepared;
            var outcome = (LocalGameplayOutcome)(transaction?.Success ?? result).Outcome!;
            Check.True(outcome.Result == expectedResult, $"Q{id}: {outcome.Result} {outcome.Reason}");
            Check.True(transaction?.Commit() is null);
            f.Account = await f.EntryStore.ReadLocalEntryAsync(f.Account.OwnerGuid, f.Account.Epoch, default);
            f.Assets = await f.AssetsStore.ReadAssetsAsync(f.Account, default);
        }
        var active = quests.ToImmutableDictionary(q => q.Id, q => LocalQuestsRules.InitialActive(q, now));
        await f.Save(hero with { Level = 110, Gameplay = hero.Gameplay with { Quests = hero.Gameplay.Quests with { Active = active } } });
        await Claim(21064, LocalGameplayStatus.Rejected);
        await Claim(21390, LocalGameplayStatus.Rejected);
        var executor = new LocalCommerceExecutor(f.AssetsStore, new DummyCommerceCatalog(), items, new SeedExecutor());
        var expected = new LocalCommerceOwnerScope(f.Account.Account, f.Account.OwnerGuid, f.Account.Epoch, hero.Id, 0);
        var clear = new LocalBakalQuestClear(123, now.ToUnixTimeSeconds() - 10, now.AddSeconds(1), hero.Id,
            LocalRaidMode.Normal, 5000, true, false, false, true);
        LocalSystemMailCommand Delivery(LocalBakalQuestClear fact, bool loot = true)
        {
            ImmutableArray<LocalAssetGrant> grants = loot ? [LocalGiftBoxRules.Grant(items.Get(10336284)!, 1, now)] : [];
            return new LocalSystemMailCommand(fact.DeliveryKey, new("Bakal", "Reward", "Victory", 0, grants),
                (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds(), true) { ExpectedScope = expected, BakalClear = fact };
        }
        async Task Deliver(LocalSystemMailCommand command, bool write, bool commit = true,
            LocalCommerceStatus status = LocalCommerceStatus.MailDelivered)
        {
            var effect = await executor.ExecuteAsync(command, f.Context(), default);
            using (var prepared = effect.Prepared)
            {
                var outcome = (LocalCommerceOutcome)(prepared?.Success ?? effect).Outcome!;
                Check.Equal(status, outcome.Result);
                Check.Equal(write, prepared is not null);
                if (commit) Check.True(prepared?.Commit() is null);
            }
            f.Account = await f.EntryStore.ReadLocalEntryAsync(f.Account.OwnerGuid, f.Account.Epoch, default);
            f.Assets = await f.AssetsStore.ReadAssetsAsync(f.Account, default);
        }
        void Remaining(params uint[] counts)
        {
            for (int i = 0; i < ids.Length; i++)
            {
                var row = f.Account.Selected!.Gameplay.Quests.Active[ids[i]];
                LocalQuestsRules.ValidateActive(quests[i], row);
                Check.Equal(counts[i], row.Remaining.Single());
            }
        }
        Remaining(30, 5, 30, 1, 5, 10, 1);
        await Deliver(Delivery(clear), true, commit: false);
        Remaining(30, 5, 30, 1, 5, 10, 1);
        Check.False(f.Assets.Receipts.ContainsKey("direct-reward:" + clear.DeliveryKey));
        await Deliver(Delivery(clear) with { DeliveryKey = "pre-bakal" }, false, status: LocalCommerceStatus.Rejected);
        await Deliver(Delivery(clear with { Mode = LocalRaidMode.Guide }), false, status: LocalCommerceStatus.Rejected);
        await Deliver(Delivery(clear with { CharacterId = (ushort)(hero.Id + 1) }), false, status: LocalCommerceStatus.Rejected);
        // Earned before acceptance, delivered later. Its items remain valid.
        await Deliver(Delivery(clear with { RaidId = 101, CompletedAt = now }), true);
        Remaining(30, 5, 30, 1, 5, 10, 1);
        await Deliver(Delivery(clear with { RaidId = 102, Mode = LocalRaidMode.Hard, Anger = 5001, RaidLeader = false,
            UsedReviveCoin = true, UsedCommanderBuff = true, FirstEncounter = false }), true);
        Remaining(29, 5, 30, 1, 5, 10, 0);
        await Deliver(Delivery(clear), true);
        Remaining(28, 4, 29, 0, 4, 9, 0);
        var revision = f.Assets.Revision;
        await Deliver(Delivery(clear), false);
        await Deliver(Delivery(clear with { UsedReviveCoin = true }), false, status: LocalCommerceStatus.Rejected);
        Check.Equal(revision, f.Assets.Revision);
        Check.Equal(3u, LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == 10336284).Count);
        await Deliver(Delivery(clear with { RaidId = 124, Mode = LocalRaidMode.Hard }, loot: false), true);
        Remaining(27, 3, 28, 0, 3, 8, 0);
        for (uint n = 0; n < 28; n++)
            await Deliver(Delivery(clear with { RaidId = 200 + n, CompletedAt = now.AddSeconds(10 + n) }), true);
        Remaining(0, 0, 0, 0, 0, 0, 0);
        foreach (var q in quests)
            LocalBakalQuestRules.RequireCompleted(f.Account.Selected!, f.Assets, q);
        var missing = f.Assets with { Receipts = f.Assets.Receipts.Remove("direct-reward:" + clear.DeliveryKey) };
        Check.Throws<InvalidDataException>(() => LocalBakalQuestRules.RequireCompleted(f.Account.Selected!, missing, catalog.Get(21067)!));
        await f.Reconnect(Guid.NewGuid());
        foreach (var q in quests)
        {
            await Claim(q.Id, LocalGameplayStatus.Completed);
            var revisionAfterClaim = f.Assets.Revision;
            await Claim(q.Id, LocalGameplayStatus.Completed);
            Check.Equal(revisionAfterClaim, f.Assets.Revision);
            var reward = q.Rewards.Single();
            Check.Equal(reward.Count, LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == reward.Template).Count);
        }
    }
}

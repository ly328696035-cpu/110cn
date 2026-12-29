using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class CommerceIntegrationTests
{
    private sealed class GiftOwnerClock(DateTimeOffset start) : TimeProvider
    {
        internal DateTimeOffset Now = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task SpringBatchWindow(string path, string profile, bool providerOnly)
    {
        using var provider = new PvfResourceProvider(path, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalPvfGiftBoxCatalog(provider);
        catalog.Prepare([490714231]);
        var gift = catalog.Get(490714231)!;
        var end = DateTimeOffset.FromUnixTimeSeconds(gift.Template.ResourceExpiration!.Value);
        var clock = new GiftOwnerClock(end.AddSeconds(-2));
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Save(f.Account.Selected! with { Level = 110 });
        var seeded = LocalAssetMutations.PlanGrant(f.Account, f.Assets,
            LocalGiftBoxRules.Grant(gift.Template, 3, clock.Now));
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        var before = await f.ReadFactsAsync();
        var source = f.Assets.Items.Single(i => i.Template.TemplateId == 490714231);
        var request = RandomCommand(58, source.Slot) with { OpenCount = 2 };
        var executor = new LocalCommerceExecutor(f.AssetsStore, new GiftCatalog(gift),
            new LocalPvfItemTemplates(provider), f.Executor(), timeProvider: clock,
            clock: providerOnly ? null : () => clock.Now);
        if (!providerOnly)
        {
            var first = await executor.ExecuteAsync(request, f.Context(), default);
            using var cancel = first.Prepared;
            Check.True(cancel is not null, "110CN C160 spring batch should prepare before its deadline");
            clock.Now = end;
            var failure = cancel!.Commit();
            Check.True(failure?.Outcome is LocalCommerceOutcome { Result: LocalCommerceStatus.PersistenceFailure },
                $"C160 spring batch expiry must cancel both boxes. Committed: {failure is null}");
            Check.Equal(before, await f.ReadFactsAsync());
        }
        clock.Now = end.AddSeconds(-1);
        var effect = await executor.ExecuteAsync(RandomCommand(59, source.Slot) with { OpenCount = 2 }, f.Context(), default);
        using (var write = effect.Prepared)
        {
            Check.True(write is not null,
                $"C160 spring batch should prepare with the owner's valid time. {(effect.Outcome as LocalCommerceOutcome)?.Reason}");
            Check.True(write!.Commit() is null);
        }
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(1u, f.Assets.Items.Single(i => i.InstanceId == source.InstanceId).Count);
        Check.Equal(4u, f.Assets.Items.Single(i => i.Location == 45 && i.Template.TemplateId == 490714282).Count);
        Check.Equal(1, f.Assets.Receipts.Values.Count(i => i.Key.StartsWith("gift-batch:v1:", StringComparison.Ordinal)));
    }

    private enum GiftWindowCase { Payment, Reward, Merge, Source, Special, Contract, Unrelated, Accepted, Suppressed }

    private static async Task GiftWindow(GiftWindowCase mode)
    {
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        var now = mode == GiftWindowCase.Special ? DateTimeOffset.FromUnixTimeSeconds(GiftExpiry - 2) : GiftNow;
        long end = now.AddSeconds(2).ToUnixTimeSeconds();
        var source = GiftTemplate(GiftBoxId) with { ResourceExpiration = mode == GiftWindowCase.Source ? end : null };
        var payment = GiftTemplate(GiftMaterialId) with
        {
            ResourceExpiration = mode is GiftWindowCase.Payment or GiftWindowCase.Accepted or GiftWindowCase.Suppressed
                or GiftWindowCase.Unrelated ? end : null
        };
        var result = GiftTemplate(GiftStackId) with
        {
            ResourceExpiration = mode is GiftWindowCase.Reward or GiftWindowCase.Merge ? end : null
        };
        var reward = RandomReward(1) with { Template = result };
        if (mode == GiftWindowCase.Special)
        {
            const string script = "[equipment type]\n`[artifact green]` 0\n[usable job]\n`[all]`\n[durability]\n60\n"
                + "[expiration date]\n`2030-10-28 06:00:00`\n";
            reward = new(60401, 1, null) { SpecialProduct = LocalPvfGiftSpecialResources.Parse(60401, script, Hash) };
        }
        else if (mode == GiftWindowCase.Contract)
        {
            var contract = result with { TemplateId = 499990052, ResourceExpiration = end };
            LocalContractRegistry.Register(contract.TemplateId, new(LocalPremiumRules.Growth, 15));
            reward = new(contract.TemplateId, 1, contract);
        }
        var gift = RandomGift(new LocalGiftBoxRandomPool(1, [new(1, reward)])) with
        {
            Template = source,
            Materials = mode == GiftWindowCase.Unrelated ? [] : [new(payment.TemplateId, 1)]
        };
        var grants = new List<LocalAssetGrant> { LocalGiftBoxRules.Grant(source, 3, now), LocalGiftBoxRules.Grant(payment, 3, now) };
        if (mode == GiftWindowCase.Merge) grants.Add(LocalGiftBoxRules.Grant(result, 1, now));
        var seeded = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], [.. grants], new());
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        var before = await f.ReadFactsAsync();
        var original = f.Assets;
        var slot = f.Assets.Items.Single(i => i.Template.TemplateId == GiftBoxId).Slot;
        var command = RandomCommand(77, slot) with { OpenCount = 2 };
        var executor = new LocalCommerceExecutor(f.AssetsStore, new GiftCatalog(gift), new GiftTemplates(),
            f.Executor(), clock: () => now);
        var effect = await executor.ExecuteAsync(command, f.Context(), default);
        bool cancelled = mode is GiftWindowCase.Payment or GiftWindowCase.Reward or GiftWindowCase.Merge or GiftWindowCase.Source
            or GiftWindowCase.Special or GiftWindowCase.Contract;
        using (var write = effect.Prepared)
        {
            Check.True(write is not null, $"C160 {mode} failed to prepare. {(effect.Outcome as LocalCommerceOutcome)?.Reason}");
            now = DateTimeOffset.FromUnixTimeSeconds(mode == GiftWindowCase.Accepted ? end - 1 : end);
            var failure = write!.Commit();
            if (cancelled)
                Check.True(failure?.Outcome is LocalCommerceOutcome { Result: LocalCommerceStatus.PersistenceFailure },
                    $"C160 {mode} deadline should cancel. Committed: {failure is null}");
            else
                Check.True(failure is null);
        }
        if (cancelled) Check.Equal(before, await f.ReadFactsAsync());
        await f.Reconnect(Guid.NewGuid());
        uint Count(uint id) => f.Assets.Items.SingleOrDefault(i => i.Template.TemplateId == id)?.Count ?? 0;
        Check.Equal(cancelled ? 3u : 1u, Count(GiftBoxId));
        Check.Equal(cancelled || mode == GiftWindowCase.Unrelated ? 3u : 1u, Count(GiftMaterialId));
        Check.Equal(cancelled ? (mode == GiftWindowCase.Merge ? 1u : 0u) : 2u, Count(GiftStackId));
        Check.Equal(cancelled ? 0 : 1, f.Assets.Receipts.Values.Count(i => i.Key.StartsWith("gift-batch:v1:", StringComparison.Ordinal)));
        if (mode == GiftWindowCase.Special) Check.Equal(0, f.Account.Selected!.Gameplay.SpecialAssets.Items.Length);
        if (mode == GiftWindowCase.Contract) Check.Equal(original.Premium.GrowthExpiresAt, f.Assets.Premium.GrowthExpiresAt);
        if (cancelled)
            foreach (var item in original.Items)
                Check.True(LocalItemRules.Same(item, f.Assets.Items.Single(i => i.InstanceId == item.InstanceId)));
    }

    private static Task AvatarWindow()
    {
        var template = GiftTemplate(GiftBoxId) with { TemplateId = 490709620, ResourceExpiration = 1_684_965_600 };
        var (account, before) = GiftState(template);
        var definition = new BoxCatalog(template).Definition;
        var command = BoxCommand() with { Slot = 65 };
        var end = DateTimeOffset.FromUnixTimeSeconds(template.ResourceExpiration!.Value);
        Check.Throws<InvalidDataException>(() => LocalAvatarBoxRules.Plan(account, before, command, definition, end, out _));
        var character = LocalAvatarBoxRules.Plan(account, before, command, definition, end.AddSeconds(-1), out var after);
        Check.Equal(9, character.Gameplay.SpecialAssets.Items.Length);
        Check.Equal(0, after.Items.Length);
        return Task.CompletedTask;
    }

    private static Task DirectContractWindow()
    {
        var template = GiftTemplate(GiftBoxId) with { TemplateId = 499990051, ResourceExpiration = 1_684_965_600 };
        LocalContractRegistry.Register(template.TemplateId, new(LocalPremiumRules.Growth, 15));
        var (account, before) = GiftState(template);
        var end = DateTimeOffset.FromUnixTimeSeconds(template.ResourceExpiration!.Value);
        Check.Throws<InvalidDataException>(() => LocalContractActivation.ActivateDirectSlot(account, before, 65, 1, end));
        var (after, proof) = LocalContractActivation.ActivateDirectSlot(account, before, 65, 1, end.AddSeconds(-1));
        Check.Equal(1u, proof.ConsumedItems[before.Items.Single().InstanceId]);
        Check.Equal(end.AddSeconds(-1).AddDays(15).ToUnixTimeSeconds(), after.Premium.GrowthExpiresAt);
        Check.Equal(0, after.Items.Length);
        return Task.CompletedTask;
    }
}

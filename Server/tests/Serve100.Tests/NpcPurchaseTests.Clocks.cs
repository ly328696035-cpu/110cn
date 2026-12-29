using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class NpcPurchaseTests
{
    private static async Task FrozenCheckout(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = new LocalCommerceCatalog(provider);
        catalog.Prepare();
        var initial = DateTimeOffset.FromUnixTimeSeconds(1_680_000_000);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Save(f.Account.Selected! with { Level = 110 });
        await f.Position(38, 0, 100, 100);
        foreach (var (npc, shop, product) in new (uint, uint, uint)[]
        {
            (26, 35, 490020110), (100001593, 100000619, 10333177),
            (20460, 400000023, 490017171), (100001774, 100000694, 10349225)
        })
        {
            var offer = catalog.ResolveNpc(f.Account.Selected!, npc, shop, product);
            var payment = offer.Purchase!.Payments.Single();
            var at = payment.Template.ResourceExpiration is { } fixedEnd
                ? DateTimeOffset.FromUnixTimeSeconds(fixedEnd - 144000) : initial;
            var planned = LocalAssetMutations.PlanGrant(f.Account, f.Assets,
                LocalGiftBoxRules.Grant(payment.Template, payment.Count, at));
            var before = LocalItemRules.WithItems(planned,
                LocalItemRules.All(planned).Select(r => r.InstanceId == Guid.Empty ? r with { InstanceId = Guid.NewGuid() } : r));
            var source = LocalItemRules.All(before).Single(i => i.Template.TemplateId == payment.Template.TemplateId);
            long deadline = LocalFixedExpirationPolicy.EffectiveExpiry(source)!.Value;
            var proof = new LocalNpcPurchaseProof(new(42, product, 1, npc, shop),
                DateTimeOffset.FromUnixTimeSeconds(deadline - 1), 0);
            var plan = LocalNpcPurchaseRules.Plan(f.Account, before, proof, catalog);
            LocalNpcPurchaseRules.Validate(f.Account, before, plan.Character, plan.Assets, proof, catalog);
            Check.True(LocalItemRules.All(plan.Assets).All(r => r.InstanceId != source.InstanceId));
            Check.True(LocalItemRules.All(plan.Assets).Any(r => r.Template.TemplateId == product && r.Count == 1));
            foreach (int step in new[] { 1, 2 })
            {
                var expired = proof with { PurchasedAt = proof.PurchasedAt.AddSeconds(step) };
                Check.Throws<InvalidDataException>(() => LocalNpcPurchaseRules.Plan(f.Account, before, expired, catalog));
                Check.Throws<InvalidDataException>(() =>
                    LocalNpcPurchaseRules.Validate(f.Account, before, plan.Character, plan.Assets, expired, catalog));
            }
        }

        const uint output = 10349225;
        var request = new LocalNpcBuyCommand(43, output, 1, 100001774, 100000694);
        var sale = catalog.ResolveNpc(f.Account.Selected!, request.Npc, request.Shop, request.Template);
        var cost = sale.Purchase!.Payments.Single();
        Check.Equal(10349138u, cost.Template.TemplateId);
        var seeded = LocalAssetMutations.PlanGrant(f.Account, f.Assets, LocalGiftBoxRules.Grant(cost.Template, cost.Count, initial));
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
            write.Commit();
        await f.Reconnect(Guid.NewGuid());
        var stack = LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == cost.Template.TemplateId);
        var expiry = DateTimeOffset.FromUnixTimeSeconds(LocalFixedExpirationPolicy.EffectiveExpiry(stack)!.Value);
        var now = expiry.AddSeconds(-1);
        var executor = new LocalCommerceExecutor(f.AssetsStore, catalog, new Items(sale), new FoundationExecutor(), clock: () => now);
        string facts = await f.ReadFactsAsync();
        var attempt = await executor.ExecuteAsync(request, f.Context(), default);
        using (var pending = attempt.Prepared)
        {
            Check.True(pending is not null, (attempt.Outcome as LocalCommerceOutcome)?.Reason ?? "Expected pending checkout");
            now = expiry;
            Check.True(pending!.Commit()?.Outcome is LocalCommerceOutcome { Result: LocalCommerceStatus.PersistenceFailure });
        }
        Check.Equal(facts, await f.ReadFactsAsync());
        var expiredAttempt = await executor.ExecuteAsync(request, f.Context(), default);
        Check.True(expiredAttempt.Prepared is null);
        Check.Equal(facts, await f.ReadFactsAsync());
        now = expiry.AddSeconds(-1);
        await Buy(f, executor, new(44, request.Template, 1, request.Npc, request.Shop));
        var delivered = LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == output);
        await f.Reconnect(Guid.NewGuid());
        Check.True(LocalItemRules.All(f.Assets).All(i => i.InstanceId != stack.InstanceId));
        Check.True(LocalItemRules.Same(delivered, LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == output)));
    }
}

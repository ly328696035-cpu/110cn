using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class AvatarEmblemTests
{
    private static Task CombineBeforeEnd(string path, string profile, uint id, long end)
    {
        using var provider = new PvfResourceProvider(path, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalEmblemCompoundCatalog(provider, new LocalPlayerMailPolicy(provider, items));
        catalog.Prepare([id]);
        var input = catalog.Source(id)!.Template;
        var (account, empty) = AvatarServiceTestSeed.Empty();
        var granted = DateTimeOffset.FromUnixTimeSeconds(end - (id == 2500005 ? 259200 : 600));
        var seeded = LocalAssetMutations.PlanChange(account, empty, [], id == 2500005
            ? [LocalGiftBoxRules.Grant(input, 1, granted), LocalGiftBoxRules.Grant(input, 1, granted.AddSeconds(60))]
            : [LocalGiftBoxRules.Grant(input, 2, granted)], new());
        var before = LocalItemRules.WithItems(seeded, LocalItemRules.All(seeded).Select(row => row with { InstanceId = Guid.NewGuid() }));
        var sources = LocalItemRules.All(before).OrderBy(i => i.Slot).ToArray();
        Check.Equal(id == 2500005 ? 2 : 1, sources.Length);
        Check.Equal(end, sources[0].Attributes.ExpiresAt!.Value);
        if (sources.Length == 2) Check.Equal(end + 60, sources[1].Attributes.ExpiresAt!.Value);
        var request = new LocalEmblemCompoundCommand(30, [new(sources[0].Slot, id), new(sources[^1].Slot, id)]);
        LocalEmblemCompoundPlan Plan(long accepted) =>
            LocalEmblemCompoundRules.Plan(account, before, request, catalog, accepted, 572);
        Check.Throws<InvalidDataException>(() => Plan(end));
        var plan = Plan(end - 1);
        LocalEmblemCompoundRules.ValidatePlan(account, before, plan);
        Check.True(!LocalItemRules.All(plan.Assets).Any(row => sources.Any(x => x.InstanceId == row.InstanceId)));
        var rewards = LocalItemRules.All(plan.Assets).Where(row => LocalEmblemRules.IsEmblem(row.Template)).ToArray();
        Check.True(rewards.Length > 0);
        foreach (var item in rewards)
        {
            Check.Equal(end, item.Attributes.ExpiresAt!.Value);
            Check.Equal((int)end, BinaryPrimitives.ReadInt32LittleEndian(item.Raw119.AsSpan(56, 4)));
        }
        return Task.CompletedTask;
    }

    private static async Task TimedEmbedding(bool avatar, bool cancel)
    {
        await using var f = await Create();
        var catalog = new Catalog();
        long end = cancel ? Now + 3600 : 1_684_965_600;
        long accepted = end - 1;
        var material = Emblem(2520001) with { PvfGiftItem = true, ResourceExpiration = end };
        var seed = LocalAssetMutations.PlanChange(f.Account, f.Assets, [],
            [LocalGiftBoxRules.Grant(material, 2, DateTimeOffset.FromUnixTimeSeconds(end - 120))], new());
        using (var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seed, default))
        {
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        var target = Slot(f, 700001);
        if (!avatar)
        {
            var drill = LocalEquipmentSocketRules.Plan(f.Account, f.Assets,
                new(12, target, 700001, Slot(f, LocalEquipmentSocketRules.MaterialTemplate)), catalog, accepted);
            using var opened = await f.AssetsStore.PrepareEquipmentSocketAsync(f.Account, f.Assets, drill, default);
            opened.Commit();
            f.Account = opened.ProposedAccount;
            f.Assets = opened.ProposedAssets;
        }

        var first = LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == 2520001);
        Check.Equal(end, first.Attributes.ExpiresAt!.Value);
        var old = await f.ReadFactsAsync();
        int Socket(int index)
        {
            if (avatar)
                return BinaryPrimitives.ReadInt32LittleEndian(f.Account.Selected!.Gameplay.SpecialAssets.Items
                    .Single().Avatar!.Sockets.AsSpan(2 + index * 6, 4));
            return BinaryPrimitives.ReadInt32LittleEndian(LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId == 700001)
                .Raw119.AsSpan(61 + index * 4, 4));
        }
        int left = Socket(0), right = Socket(1);
        ICommandExecutor executor = avatar
            ? new LocalEmblemExecutor(f.AssetsStore, catalog, f.Executor(), () => accepted)
            : new LocalEquipmentEmblemExecutor(f.AssetsStore, catalog, f.Executor(), () => accepted);
        var rows = new LocalEmblemSlot[] { new(first.Slot, 2520001, 0), new(first.Slot, 2520001, 1) };
        SessionCommand request = avatar
            ? new LocalEmblemCommand(13, 1, 0, AvatarTemplate().TemplateId, [.. rows])
            : new LocalEquipmentEmblemCommand(13, target, 700001, [.. rows]) { TargetLocation = 0 };
        var effect = await executor.ExecuteAsync(request, f.Context(), default);
        using (var write = effect.Prepared)
        {
            Check.True(write is not null, $"Expected both sockets to be prepared before expiry. Got {effect.Outcome?.Status}");
            if (cancel) accepted = end;
            var failure = write!.Commit();
            if (cancel) Check.Equal("PersistenceFailure", failure?.Outcome?.Status ?? "Committed");
            else Check.True(failure is null);
        }
        if (cancel)
        {
            Check.Equal(old, await f.ReadFactsAsync());
            var expired = await executor.ExecuteAsync(request, f.Context(), default);
            using var pending = expired.Prepared;
            Check.True(pending is null && expired.Outcome?.Status == "Rejected");
        }
        await f.Reconnect(Guid.NewGuid());
        Check.Equal(cancel ? left : 2520001, Socket(0));
        Check.Equal(cancel ? right : 2520001, Socket(1));
        var saved = LocalItemRules.All(f.Assets).SingleOrDefault(i => i.InstanceId == first.InstanceId);
        Check.True(cancel ? saved is not null && LocalItemRules.Same(first, saved) : saved is null);
    }
}

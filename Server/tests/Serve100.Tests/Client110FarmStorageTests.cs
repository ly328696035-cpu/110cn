using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static class Client110FarmStorageTests
{
    public static IEnumerable<(string, Func<Task>)> FullCases()
    {
        if (Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is { Length: > 0 } pvf
            && Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is { Length: > 0 } profile)
            yield return ("110CN farm storage MySQL planting, cancellation, rollback, reconnect and single harvest",
                () => Persistence(pvf, profile));
    }

    private static async Task Persistence(string pvf, string profile)
    {
        const uint field = 20, strawberry = 10332626, fruit = 10332583;
        const long now = 1_800_000_000;
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var templates = new LocalPvfItemTemplates(provider);
        var catalog = Client110FarmCatalog.Create(provider, templates);
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Position(136, 0, 100, 100);
        var farm = (IClient110FarmStore)f.AssetsStore;
        var layout = (IClient110DungeonAndLifeStore)f.AssetsStore;
        var plant = new Client110FarmCommand(1, field, strawberry);
        var cancel = new Client110FarmCommand(2, field, strawberry);
        var harvest = new Client110FarmCommand(3, field, strawberry);
        Task<Client110DungeonAndLifeState> Read() => layout.ReadAsync(f.Account.Account, default);
        async Task<uint> Count(uint id)
        {
            var saved = await f.AssetsStore.ReadAssetsAsync(f.Account, default);
            return saved.Items.SingleOrDefault(x => x.Location == 0 && x.Slot is >= 233 and <= 288
                && x.Template.TemplateId == id)?.Count ?? 0;
        }
        async Task Commit(Client110FarmCommand command, long time)
        {
            var pending = await farm.PrepareFarmAsync(f.Account, f.Assets, command, catalog, time, default)
                ?? throw new InvalidDataException("Expected a valid farm transaction");
            using var write = pending.Write;
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }
        async Task Reject(Client110FarmCommand command, long time)
        {
            var pending = await farm.PrepareFarmAsync(f.Account, f.Assets, command, catalog, time, default);
            pending?.Write.Dispose();
            Check.True(pending is null);
        }

        templates.Prepare([strawberry, fruit]);
        var grant = LocalAssetsRules.PlanGrant(f.Account, f.Assets,
            LocalGiftBoxRules.Grant(templates.Get(strawberry)!, 3, DateTimeOffset.FromUnixTimeSeconds(now)));
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, grant, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        Check.True(await layout.TryMutateAsync(f.Account, state => state with
        {
            Buildings = [new(2, 4, 4), new(field, 10, 5)], FarmGold = 73, RemovedTrees = [8]
        }, default));
        // Closing a prepared transaction must restore both the seed and the unplanted plot.
        var abandoned = await farm.PrepareFarmAsync(f.Account, f.Assets, plant, catalog, now, default)
            ?? throw new InvalidDataException("Expected prepared planting");
        abandoned.Write.Dispose();
        Check.Equal(3u, await Count(strawberry));
        Check.True((await Read()).Crops.IsEmpty);
        await Commit(plant, now);
        Check.Equal(2u, await Count(strawberry));
        Check.Equal(56u, (await Read()).PlayPoint);
        await Reject(plant, now);
        long revision = f.Assets.Revision;
        await Commit(cancel, now + 1);
        Check.Equal(revision, f.Assets.Revision);
        Check.Equal(2u, await Count(strawberry));
        Check.True((await Read()).Crops.IsEmpty && (await Read()).PlayPoint == 56);
        await Reject(cancel, now + 1);

        await Commit(plant, now + 10);
        var oldAccount = f.Account;
        var oldAssets = f.Assets;
        await f.Reconnect(Guid.NewGuid());
        var growing = await Read();
        Check.Equal(new Client110FarmCrop(field, strawberry, (uint)(now + 310)), growing.Crops.Single());
        Check.Equal(52u, growing.PlayPoint);
        Check.Equal(1u, await Count(strawberry));
        await Reject(harvest, now + 309);
        await Check.ThrowsAsync<LocalEntryLeaseException>(async () =>
        {
            var stale = await farm.PrepareFarmAsync(oldAccount, oldAssets, harvest, catalog, now + 310, default);
            stale?.Write.Dispose();
        });

        // Fail the farm save after the asset changes have been staged.
        await f.ExecuteMySqlAsync("CREATE TRIGGER reject_crop BEFORE UPDATE ON foundation_state FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='farm rollback'");
        await Check.ThrowsAsync<LocalEntryPersistenceException>(() => Commit(harvest, now + 310));
        await f.ExecuteMySqlAsync("DROP TRIGGER reject_crop");
        Check.Equal(growing.Crops.Single(), (await Read()).Crops.Single());
        Check.Equal(0u, await Count(fruit));
        await Commit(harvest, now + 310);
        await Reject(harvest, now + 310);
        await f.Reconnect(Guid.NewGuid());
        var final = await Read();
        Check.True(final.Crops.IsEmpty && final.PlayPoint == 52 && final.FarmGold == 73);
        Check.True(final.Buildings.Single(x => x.BuildingId == field) == new Client110DnlBuilding(field, 10, 5) && final.RemovedTrees.Single() == 8);
        Check.Equal(1u, await Count(strawberry));
        Check.Equal(1u, await Count(fruit));
    }
}

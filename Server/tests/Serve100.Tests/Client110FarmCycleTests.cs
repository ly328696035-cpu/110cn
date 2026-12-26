using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static class Client110FarmCycleTests
{
    public static IEnumerable<(string, Func<Task>)> FullCases()
    {
        if (Environment.GetEnvironmentVariable("DNF110_PVF_PATH") is { Length: > 0 } pvf
            && Environment.GetEnvironmentVariable("DNF110_PROFILE_PATH") is { Length: > 0 } profile)
            yield return ("110CN farm cycle all 12 real bags to seeds, planting, timers, full inventory and harvest",
                () => Cycle(pvf, profile));
    }

    // Each tuple is independent of the code that parses the seed COS and bag recipes.
    private static readonly (uint Bag, uint Seed, uint Product, uint Seconds, uint Points)[] Rows =
    [
        (10333134, 10332626, 10332583,   300,  4),
        (10333135, 10332627, 10332584,   900,  3),
        (10333136, 10332628, 10332585,   900,  3),
        (10333137, 10332635, 10332586,  3000,  5),
        (10333138, 10332629, 10332587,   720,  5),
        (10333139, 10332636, 10332588,  3600,  7),
        (10333140, 10332630, 10332589,   600,  4),
        (10333141, 10332631, 10332590,  1560,  7),
        (10333142, 10332632, 10332591,  1320,  8),
        (10333143, 10332637, 10332592, 10800, 12),
        (10333144, 10332633, 10332593,  1800,  2),
        (10333145, 10332634, 10332594,  2400,  2)
    ];

    private static uint Count(LocalAssetsSnapshot assets, uint id) =>
        LocalItemRules.All(assets).Where(row => row.Location == 0 && row.Template.TemplateId == id)
            .Aggregate(0u, (sum, row) => checked(sum + row.Count));

    private static async Task Cycle(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var catalog = Client110FarmCatalog.Create(provider, new LocalPvfItemTemplates(provider));
        var bags = new LocalPvfGiftBoxCatalog(provider);
        bags.Prepare(Rows.Select(r => r.Bag));
        Check.True(catalog.Seeds.Keys.ToHashSet().SetEquals(Rows.Select(r => r.Seed)));
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        await f.Save(f.Account.Selected! with { Level = 110 });
        await f.Position(136, 0, 100, 100);

        async Task Save(LocalAssetsSnapshot assets)
        {
            using var write = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, assets, default);
            write.Commit();
            f.Account = write.ProposedAccount;
            f.Assets = write.ProposedAssets;
        }

        const uint field = 20;
        const long start = 1_800_000_000;
        long now = start;
        var grants = Rows.Select(row => LocalGiftBoxRules.Grant(bags.Get(row.Bag)!.Template, 1,
            DateTimeOffset.FromUnixTimeSeconds(start))).ToImmutableArray();
        await Save(LocalAssetMutations.PlanChange(f.Account, f.Assets, [], grants, new()));
        long gold = f.Assets.Gold;
        var state = new Client110DungeonAndLifeState { Buildings = [new(2, 4, 4), new(field, 10, 5), new(5, 25, 12, 2)], FarmGold = 73 };
        Check.Equal((5u, 2u), catalog.Fountain[2]);
        uint points = Client110FarmRules.AvailablePoints(state, catalog, now);
        Check.Equal(62u, points);
        foreach (var (bag, seed, product, seconds, cost) in Rows)
        {
            var source = LocalItemRules.All(f.Assets).Single(x => x.Location == 0 && x.Template.TemplateId == bag);
            await Save(LocalGiftBoxRules.Open(f.Account, f.Assets, source.Slot, [], bags.Get(bag)!,
                DateTimeOffset.FromUnixTimeSeconds(now)));
            Check.Equal(0u, Count(f.Assets, bag));
            Check.Equal(3u, Count(f.Assets, seed));
            var plant = new Client110FarmCommand(1, field, seed);
            var harvest = new Client110FarmCommand(3, field, seed);
            Client110FarmResult? Plan(Client110FarmCommand command, long time) =>
                Client110FarmRules.Plan(f.Account, f.Assets, state, command, catalog, time);
            Check.True(Plan(plant with { FieldId = 19 }, now) is null);
            Check.True(Plan(plant with { FieldId = 21 }, now) is null);
            Check.True(Client110FarmRules.Plan(f.Account, f.Assets,
                state with { Buildings = [new(2, 4, 4), new(field, 10, 5, IsStored: 1)] }, plant, catalog, now) is null);
            var ordinary = Client110FarmRules.Plan(f.Account, f.Assets,
                state with { Buildings = [new(2, 4, 4), new(field, 10, 5)] }, plant, catalog, now);
            Check.Equal((uint)(now + seconds), ordinary!.Next.Crops.Single().ReadyAt);

            var planted = Plan(plant, now) ?? throw new InvalidDataException($"Bag {bag} supplied unplantable seed {seed}");
            Check.True(Client110FarmRules.Plan(f.Account, f.Assets,
                state with { PlayPoint = 0, FarmDay = planted.Next.FarmDay }, plant, catalog, now) is null);
            points -= cost;
            long ready = now + seconds - seconds / 20;
            Check.Equal(new Client110FarmCrop(field, seed, (uint)ready), planted.Next.Crops.Single());
            Check.Equal(points, planted.Next.PlayPoint);
            Check.Equal(2u, Count(planted.Assets, seed));
            await Save(planted.Assets);
            state = planted.Next;
            Check.True(Plan(plant, now) is null && Plan(harvest, ready - 1) is null);
            Check.True(Plan(harvest with { SeedId = seed == Rows[0].Seed ? Rows[1].Seed : Rows[0].Seed }, ready) is null);
            Check.Equal(0u, Count(f.Assets, product));

            // Fill only the open ingredient slots. The real account must still be
            // able to collect its mature crop after making space.
            var inventory = LocalItemRules.All(f.Assets).ToList();
            var sample = inventory.Single(row => row.Location == 0 && row.Template.TemplateId == seed);
            var target = catalog.Items[product];
            for (ushort slot = target.FirstBagSlot; slot <= LocalItemRules.BagLastSlot(target, f.Assets); slot++)
                if (!inventory.Any(row => row.Location == 0 && row.Slot == slot))
                    inventory.Add(sample with { Slot = slot, InstanceId = Guid.NewGuid() });
            var full = LocalItemRules.WithItems(f.Assets, inventory);
            Check.True(Client110FarmRules.Plan(f.Account, full, state, harvest, catalog, ready) is null);
            Check.Equal(seed, state.Crops.Single().SeedId);

            var picked = Plan(harvest, ready) ?? throw new InvalidDataException($"Seed {seed} failed harvest at its exact deadline");
            Check.True(picked.Next.Crops.IsEmpty);
            Check.Equal(points, picked.Next.PlayPoint);
            Check.Equal(73u, picked.Next.FarmGold);
            Check.Equal(1u, Count(picked.Assets, product));
            await Save(picked.Assets);
            state = picked.Next;
            Check.True(Plan(harvest, ready) is null);
            now = ready;
        }
        Check.Equal(start + 26505, now);
        Check.Equal(0u, state.PlayPoint);
        var restored = await (await f.ColdMySqlStoreAsync()).ReadAssetsAsync(f.Account, default);
        Check.Equal(gold, restored.Gold);
        foreach (var row in Rows)
        {
            Check.Equal(0u, Count(restored, row.Bag));
            Check.Equal(2u, Count(restored, row.Seed));
            Check.Equal(1u, Count(restored, row.Product));
        }
    }
}

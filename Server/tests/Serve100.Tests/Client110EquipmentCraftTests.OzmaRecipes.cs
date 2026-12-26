using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Tests;

public static partial class Client110EquipmentCraftTests
{
    private static Task OzmaRecipeOptions(string pvf, string profile)
    {
        using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var items = new LocalPvfItemTemplates(provider);
        var catalog = new LocalClient110WorkshopCatalog(provider, items, new(provider), new(provider));
        // Separation must be able to reconstruct a donor without borrowing the workshop's template cache.
        var growth = new Client110GrowthCatalog(provider, new LocalPvfItemTemplates(provider));
        var equipment = provider.ReadCommerceIndex("equipment").Entries;
        var account = ReadyAccount();
        var now = DateTimeOffset.UtcNow;
        var designs = Enumerable.Range(10325766, 25).Concat(Enumerable.Range(490024643, 25)).Select(x => (uint)x).ToArray();
        var targets = new Dictionary<ushort, uint>
        {
            [15] = 100150753, [17] = 100250730, [18] = 100200712, [19] = 100301054, [23] = 100353331
        };
        items.Prepare(designs.Concat(targets.Values).Concat([10312876u, 10309021u, 490021192u, 3167u]));
        var pools = new HashSet<uint>();
        var products = new Dictionary<uint, uint>();
        foreach (uint id in designs)
        {
            var recipe = catalog.ReadRecipe(id);
            uint filmId = recipe.Product.TemplateId;
            Check.Equal((byte)3, recipe.Chance!.OzmaVariant);
            Check.True(recipe.Product.OzmaFilmVariants is { First: 1, Second: 2, Third: 3 });
            Check.True(growth.FindFusionRecipe(filmId) is { Group: 4 });
            var script = new GiftResourceScript(provider.ReadText(equipment[filmId], 1024 * 1024));
            var lane = GiftResourceScript.Integers(script.Section("fix custom ability"));
            Check.True(lane is [0, > 0]);
            if (id < 490024643)
            {
                products.Add(id - 10325766, filmId);
                Check.True(pools.Add(lane[1]));
            }
            else
                Check.Equal(products[id - 490024643], filmId);

            var inputs = Grant(MakeAssets(account, 0), LocalGiftBoxRules.Grant(items.Get(id)!, 1, now),
                LocalGiftBoxRules.Grant(items.Get(10312876)!, 200, now),
                LocalGiftBoxRules.Grant(items.Get(490021192)!, 50, now),
                LocalGiftBoxRules.Grant(items.Get(3167)!, 300, now));
            var design = LocalItemRules.All(inputs).Single(x => x.Template.TemplateId == id);
            // Seed 12345 chooses A in the ordinary grant path. These recipes must force C.
            var request = new LocalClient110RecipeCommand(1, design.Slot, 1, design, recipe, 12345) { Draw = 0 };
            var crafted = LocalClient110RecipeEnchantExecutor.PlanRecipe(account, inputs, request, now).Assets;
            LocalClient110RecipeEnchantExecutor.ValidatePlan(account, inputs, new(request, crafted, now, null));
            var donor = LocalItemRules.All(crafted).Single() with { InstanceId = Guid.NewGuid() };
            Check.Equal(filmId, donor.Template.TemplateId);
            CheckWire(donor, 3);
            RoundTrip(donor, 3);

            if (id == 490024643)
            {
                // An older A film should stay A, even though C25 produces C and C1739's new seed would pick B.
                var older = donor with { Raw119 = donor.Raw119.SetItem(114, 1) };
                RoundTrip(older, 1);
            }
        }
        Check.True(pools.SetEquals(Enumerable.Range(1, 25).Select(x => (uint)x)));
        return Task.CompletedTask;

        LocalAssetsSnapshot Grant(LocalAssetsSnapshot before, params LocalAssetGrant[] grants)
        {
            var added = LocalAssetMutations.PlanGrant(account, before, grants);
            return LocalItemRules.WithItems(added, LocalItemRules.All(added)
                .Select(x => x.InstanceId == Guid.Empty ? x with { InstanceId = Guid.NewGuid() } : x));
        }

        void RoundTrip(LocalItemAsset donor, byte option)
        {
            uint filmId = donor.Template.TemplateId;
            uint targetId = targets[donor.Template.WornSlot];
            var before = Grant(MakeAssets(account, 0, donor), LocalGiftBoxRules.Grant(items.Get(targetId)!, 1, now, 23456),
                LocalGiftBoxRules.Grant(items.Get(10312876)!, 50, now), LocalGiftBoxRules.Grant(items.Get(10309021)!, 10, now));
            var target = LocalItemRules.All(before).Single(r => r.Template.TemplateId == targetId);
            var attach = new LocalClient110FusionCommand(2, target.Slot, targetId, 0, donor.Slot, filmId, 0, -1, 0);
            var fused = LocalClient110GrowthRules.Plan(account, before, attach, growth, now.ToUnixTimeSeconds(), 1);
            LocalClient110GrowthRules.ValidatePlan(account, before, fused);
            var equipped = LocalItemRules.All(fused.Assets).Single();
            Check.Equal(target.InstanceId, equipped.InstanceId);
            Check.Equal(filmId, equipped.Attributes.Amalgamation!.SourceTemplateId);
            CheckWire(equipped, option, filmId);

            var detach = new LocalClient110SeparationCommand(3, target.Slot, targetId, 0, 0);
            var separated = LocalClient110GrowthRules.Plan(account, fused.Assets, detach, growth, now.ToUnixTimeSeconds(), 42);
            LocalClient110GrowthRules.ValidatePlan(account, fused.Assets, separated);
            var rows = LocalItemRules.All(separated.Assets);
            var clean = rows.Single(r => r.InstanceId == target.InstanceId);
            Check.True(clean.Attributes.Amalgamation is null);
            CheckWire(clean, 0);
            var returned = rows.Single(r => r.Template.TemplateId == filmId);
            Check.Equal(donor.Template.OzmaFilmVariants, returned.Template.OzmaFilmVariants);
            Check.True(LocalItemRules.OrdinaryNew(returned));
            CheckWire(returned, option);
        }

        static void CheckWire(LocalItemAsset row, byte option, uint source = 0)
        {
            var delta = Client110FestivalItemsPackets.OrdinaryBagDeltaWithWallet188(null, [LocalAssetsModule.ItemView(row)]);
            Check.Equal(191, delta.Length);
            Check.Equal(row.Template.TemplateId, BinaryPrimitives.ReadUInt32LittleEndian(delta.AsSpan(3 + 2)));
            Check.Bytes([option, 0, 0, 0, 0], delta.AsSpan(3 + 114, 5).ToArray());
            Check.Equal(source, BinaryPrimitives.ReadUInt32LittleEndian(delta.AsSpan(3 + 124)));
        }
    }
}

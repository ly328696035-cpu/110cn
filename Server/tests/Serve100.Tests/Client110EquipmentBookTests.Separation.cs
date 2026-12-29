using Serve100.Game;

namespace Serve100.Tests;

public static partial class Client110EquipmentBookTests
{
    private static Task SeparationSource(bool legacy)
    {
        const uint receiverId = 100051112, filmId = 100230903;
        var account = ReadyAccount();
        var target = MakeEquip(receiverId, 0, 9, LocalItemKind.Equipment, 14, 105, reinforce: 12);
        var material = MakeEquip(filmId, 0, 10, LocalItemKind.Equipment, 14, 105);
        var equipped = target with
        {
            Attributes = target.Attributes with
            {
                Amalgamation = new LocalAmalgamationState(filmId) { Group = legacy ? (byte)0 : (byte)6 }
            }
        };
        var before = MakeAssets(account, 30, target, material);
        var saved = MakeAssets(account, 30, equipped);
        LocalAssetsRules.Validate(before, account);
        LocalAssetsRules.Validate(saved, account);
        var attach = new LocalClient110FusionCommand(1, 9, receiverId, 0, 10, filmId, 0, -1, 0);
        var detach = new LocalClient110SeparationCommand(2, 9, receiverId, 0, 0);
        var catalog = new FakeGrowthCatalog();
        var recipe = new Client110FusionRecipe(6, filmId, 105, 110, [4], true, false, false, 20, [], 0, []);
        catalog.Templates[filmId] = material.Template;

        void Protected()
        {
            Check.Throws<InvalidDataException>(() => BookPlan(account, before, attach, catalog));
            Check.Throws<InvalidDataException>(() => BookPlan(account, saved, detach, catalog));
            Check.True(LocalItemRules.Same(equipped, saved.Items.Single()));
            Check.Equal(30L, saved.Gold);
        }

        // An ordinary item template alone cannot authorize a separation return.
        Protected();
        catalog.FusionRecipes[filmId] = recipe with { DonorTemplateId = 100220894 };
        Protected();
        catalog.FusionRecipes[filmId] = recipe;
        foreach (var other in new[]
        {
            material.Template with { TemplateId = 100220894 },
            material.Template with { WornSlot = 16 },
            EquipTemplate(filmId, LocalItemKind.Weapon, 12, 105)
        })
        {
            catalog.Templates[filmId] = other;
            Protected();
        }
        catalog.Templates[filmId] = material.Template;
        var stale = material with { Template = material.Template with { ResourceHash = new string('B', 64) } };
        Check.Throws<InvalidDataException>(() => BookPlan(account, MakeAssets(account, 30, target, stale), attach, catalog));
        var opaque = equipped with { Raw119 = equipped.Raw119.SetItem(114, 7) };
        Check.Throws<InvalidDataException>(() => BookPlan(account, MakeAssets(account, 30, opaque), detach, catalog));

        var fused = BookPlan(account, before, attach, catalog);
        Check.Equal(10L, fused.Assets.Gold);
        Check.Equal((byte)6, fused.Assets.Items.Single().Attributes.Amalgamation!.Group);
        var result = BookPlan(account, saved, detach, catalog);
        LocalClient110GrowthRules.ValidatePlan(account, saved, result);
        Check.Equal(30L, result.Assets.Gold);
        Check.True(LocalItemRules.Same(target, result.Assets.Items.Single(i => i.InstanceId == target.InstanceId)));
        Check.Equal(material.Template, result.Assets.Items.Single(i => i.Template.TemplateId == filmId).Template);
        return Task.CompletedTask;
    }
}

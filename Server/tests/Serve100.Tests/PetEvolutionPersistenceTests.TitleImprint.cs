using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class PetEvolutionPersistenceTests
{
    private static async Task TitleImprint(string pvf, string profile)
    {
        bool previous = LocalFixedExpirationPolicy.DisableFixedExpirations;
        try
        {
            LocalFixedExpirationPolicy.DisableFixedExpirations = true;
            using var provider = new PvfResourceProvider(pvf, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
            var catalog = new LocalPetEvolutionCatalog(provider);
            Check.Throws<InvalidDataException>(() => catalog.PrepareTitleImprint(490707951));
            var now = DateTimeOffset.UtcNow;
            foreach (var (ticket, input, output, cubes, cost) in new[] {
                (490714328u, 400330549u, 400330557u, 10u, 10u), (490712340u, 400330465u, 400330466u, 13u, 10u),
                (490712339u, 400330463u, 400330464u, 10u, 10u), (490707779u, 400330320u, 400330321u, 0u, 0u),
                (490707780u, 400330321u, 400330322u, 3u, 0u), (490707781u, 400330322u, 400330323u, 13u, 0u) })
            {
                var recipe = catalog.PrepareTitleImprint(ticket);
                Check.True(!catalog.IsCandidate(ticket));
                await using var f = await QuestCinematicTests.Fixture.CreateMySql();
                if (cost == 0) await f.Position(39, 0, 2000, 240);
                var grants = new List<LocalAssetGrant>
                {
                    LocalGiftBoxRules.Grant(recipe.Ticket, 1, now),
                    LocalGiftBoxRules.Grant(recipe.Title, 1, now, 12345)
                };
                if (cubes > 0) grants.Add(LocalGiftBoxRules.Grant(catalog.GetEquipmentTemplate(3037)!, cubes, now));
                var grant = LocalAssetsRules.PlanGrant(f.Account, f.Assets, [.. grants]);
                using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, grant, default))
                {
                    seed.Commit();
                    f.Account = seed.ProposedAccount;
                    f.Assets = seed.ProposedAssets;
                }
                var before = f.Assets;
                var source = before.Items.Single(x => x.Template.TemplateId == ticket);
                var title = before.Items.Single(x => x.Template.TemplateId == input);
                var selection = new LocalTitleImprintSelection(ticket, source.InstanceId, title.InstanceId, 0xff);
                var request = new LocalPetEvolutionCommand(1, source.Slot, 0, 0, 338, 0, title.Slot)
                    { ExpectedTargetTemplate = input, Imprint = selection };
                LocalPetEvolutionPlan Apply(LocalPetEvolutionCommand command, LocalAssetsSnapshot? assets = null)
                    => LocalPetEvolutionRules.Plan(f.Account, assets ?? before, command, catalog, now.ToUnixTimeSeconds());
                Check.Throws<InvalidDataException>(() => Apply(request with { Imprint = null }));
                Check.Throws<InvalidDataException>(() => Apply(request with { Imprint = selection with { Flag = 0 } }));
                Check.Throws<InvalidDataException>(() => Apply(request with { Imprint = selection with { TicketInstance = Guid.NewGuid() } }));
                Check.Throws<InvalidDataException>(() => Apply(request with { Imprint = selection with { TitleInstance = Guid.NewGuid() } }));
                Check.Throws<InvalidDataException>(() => Apply(request with { ExpectedTargetTemplate = output }));
                if (cost > 0)
                {
                    var material = before.Items.Single(x => x.Template.TemplateId == 3037);
                    Check.Throws<InvalidDataException>(() => Apply(request, before with
                        { Items = before.Items.Replace(material, material with { Count = 9 }) }));
                }
                else
                {
                    var home = f.Account.Selected! with { Town = 38, Area = 1 };
                    var atHome = f.Account with { Selected = home, Characters = [home] };
                    Check.Throws<InvalidDataException>(() => LocalPetEvolutionRules.Plan(atHome, before, request, catalog, now.ToUnixTimeSeconds()));
                }
                if (ticket == 490712339)
                {
                    var gifts = new LocalPvfGiftBoxCatalog(provider);
                    gifts.Prepare([490712249]);
                    var sealedTitle = title with
                    {
                        Template = gifts.Templates[input],
                        Attributes = title.Attributes with { Binding = 1 }, Raw119 = title.Raw119.SetItem(13, 1)
                    };
                    Check.True(sealedTitle.Template.InitialSealed);
                    var unopened = before with { Items = before.Items.Replace(title, sealedTitle) };
                    Check.Throws<InvalidDataException>(() => Apply(request, unopened));
                    // Wearing breaks the seal on the instance, not on its frozen acquisition template.
                    var equip = new LocalAssetMove(2, 0, title.Slot, input, 1, 3, 13, 0, 0, uint.MaxValue, 0, 0);
                    var worn = LocalAssetsRules.PlanContainerMove(f.Account, unopened, equip).Next;
                    var wearer = LocalAssetsRules.ProposedGameplayAccount(f.Account, unopened, f.Account.Selected!, worn);
                    var remove = equip with { Sequence = 3, SourceTemplate = 0, DestinationTemplate = input };
                    var bag = LocalAssetsRules.PlanContainerMove(wearer, worn, remove).Next;
                    var owner = LocalAssetsRules.ProposedGameplayAccount(wearer, worn, wearer.Selected!, bag);
                    var unsealed = bag.Items.Single(x => x.InstanceId == title.InstanceId);
                    var enchanted = LocalTitleEnchantCore.WithState(unsealed, new(3, 5, new string('A', 64)));
                    var ready = bag with { Items = bag.Items.Replace(unsealed, enchanted) };
                    var upgraded = LocalPetEvolutionRules.Plan(owner, ready, request, catalog, now.ToUnixTimeSeconds());
                    LocalPetEvolutionRules.ValidatePlan(owner, ready, upgraded);
                    var kept = upgraded.Assets.Items.Single(x => x.InstanceId == title.InstanceId);
                    Check.Equal(output, kept.Template.TemplateId);
                    Check.Equal(enchanted.Attributes, kept.Attributes);
                    Check.Bytes(enchanted.Raw119.AsSpan()[6..].ToArray(), kept.Raw119.AsSpan()[6..].ToArray());
                }
                Check.Throws<InvalidDataException>(() => Apply(request, before with
                    { Items = before.Items.Replace(title, title with { Attributes = title.Attributes with { Locked = true } }) }));
                var plan = Apply(request);
                LocalPetEvolutionRules.ValidatePlan(f.Account, before, plan);
                var resultRow = plan.Assets.Items.Single(x => x.InstanceId == title.InstanceId);
                var forged = resultRow with { Attributes = resultRow.Attributes with { QualitySeed = 98765 } };
                Check.Throws<InvalidDataException>(() => LocalPetEvolutionRules.ValidatePlan(f.Account, before, plan with
                {
                    Assets = plan.Assets with { Items = plan.Assets.Items.Replace(resultRow, forged) }
                }));
                Check.Throws<InvalidDataException>(() => LocalPetEvolutionRules.ValidatePlan(f.Account, before, plan with { Assets = before }));
                var facts = await f.ReadFactsAsync();
                using (var rollback = await f.AssetsStore.PreparePetEvolutionAsync(f.Account, before, plan, default)) { }
                Check.Equal(facts, await f.ReadFactsAsync());
                using (var write = await f.AssetsStore.PreparePetEvolutionAsync(f.Account, before, plan, default))
                {
                    write.Commit();
                    f.Account = write.ProposedAccount;
                }
                var after = await f.AssetsStore.ReadAssetsAsync(f.Account, default);
                Check.True(!after.Items.Any(x => x.Template.TemplateId == ticket || x.Template.TemplateId == input));
                var result = after.Items.Single(x => x.Template.TemplateId == output);
                Check.Equal(title.InstanceId, result.InstanceId);
                Check.Equal(title.Slot, result.Slot);
                Check.Equal(title.Attributes, result.Attributes);
                Check.Equal(cubes - cost, after.Items.SingleOrDefault(x => x.Template.TemplateId == 3037)?.Count ?? 0u);
                Check.Throws<InvalidDataException>(() => Apply(request, after));
            }
        }
        finally { LocalFixedExpirationPolicy.DisableFixedExpirations = previous; }
    }
}

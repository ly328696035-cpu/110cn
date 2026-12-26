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
            foreach (var (ticket, input, output, cubes) in new[] {
                (490714328u, 400330549u, 400330557u, 10u), (490712340u, 400330465u, 400330466u, 13u) })
            {
                var recipe = catalog.PrepareTitleImprint(ticket);
                Check.True(!catalog.IsCandidate(ticket));
                await using var f = await QuestCinematicTests.Fixture.CreateMySql();
                var grant = LocalAssetsRules.PlanGrant(f.Account, f.Assets,
                    LocalGiftBoxRules.Grant(recipe.Ticket, 1, now),
                    LocalGiftBoxRules.Grant(recipe.Title, 1, now, 12345),
                    LocalGiftBoxRules.Grant(catalog.GetEquipmentTemplate(3037)!, cubes, now));
                using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, grant, default))
                {
                    seed.Commit();
                    f.Account = seed.ProposedAccount;
                    f.Assets = seed.ProposedAssets;
                }
                var before = f.Assets;
                var source = before.Items.Single(x => x.Template.TemplateId == ticket);
                var title = before.Items.Single(x => x.Template.TemplateId == input);
                var material = before.Items.Single(x => x.Template.TemplateId == 3037);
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
                Check.Throws<InvalidDataException>(() => Apply(request, before with
                    { Items = before.Items.Replace(material, material with { Count = 9 }) }));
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
                Check.Equal(cubes - 10, after.Items.SingleOrDefault(x => x.Template.TemplateId == 3037)?.Count ?? 0u);
                Check.Throws<InvalidDataException>(() => Apply(request, after));
            }
        }
        finally { LocalFixedExpirationPolicy.DisableFixedExpirations = previous; }
    }
}

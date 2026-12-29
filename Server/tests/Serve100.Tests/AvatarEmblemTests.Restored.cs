using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Infrastructure.Resources;

namespace Serve100.Tests;

internal static partial class AvatarEmblemTests
{

    private static async Task RestoredEmblems(string path, string profile, int opcode)
    {
        const uint source = 10307852, gear = 100230670, drill = 2749124, ticket = 490706394;
        const long end = 1_551_304_800;
        long now = end - 1;
        using var provider = new PvfResourceProvider(path, profile, budgetPolicy: ResourceBudgetPolicy.Client110);
        var templates = new LocalPvfItemTemplates(provider);
        var sockets = new LocalEmblemSocketCatalog(provider);
        var upgrades = new LocalEmblemUpgradeCatalog(provider, sockets);
        var compound = new LocalEmblemCompoundCatalog(provider, new LocalPlayerMailPolicy(provider, templates));
        await using var f = await QuestCinematicTests.Fixture.CreateMySql();
        var actor = f.Account.Selected! with { Level = 110 };
        if (opcode == 201)
        {
            var template = AvatarTemplate() with { InitialAvatarSocketLayout = new(1, 1) };
            var avatar = new LocalSpecialAsset(Guid.Empty, template, 1, 0, new(1234567u, 37), [.. new byte[153]],
                new LocalAvatarDetail(Guid.Empty, LocalSpecialAssetsRules.InitialAvatarSockets(template), [], 0));
            actor = actor with { Gameplay = actor.Gameplay with { SpecialAssets = new LocalSpecialAssetsState([avatar]) } };
        }
        await f.Save(actor);
        var acquired = DateTimeOffset.FromUnixTimeSeconds(end - 60);
        var grants = new List<LocalAssetGrant>();
        await Client110ExpiryTestScope.Run(true, () =>
        {
            var old = new LocalPvfItemTemplates(provider).Get(source)!;
            Check.True(old.ResourceExpiration is null);
            grants.Add(LocalGiftBoxRules.Grant(old, 4, acquired));
            return Task.CompletedTask;
        });
        Check.Equal(end, templates.Get(source)!.ResourceExpiration!.Value);
        if (opcode is 907 or 1788)
        {
            var equipment = new Client110GrowthCatalog(provider, templates).PrepareEquipmentTemplate(gear)!;
            grants.Add(LocalGiftBoxRules.Grant(equipment, 1, acquired, 12345));
            grants.Add(LocalGiftBoxRules.Grant(templates.Get(drill)!, 1, acquired));
            if (opcode == 1788)
                grants.Add(LocalGiftBoxRules.Grant(templates.Get(ticket)!, 1, acquired));
        }
        var seeded = LocalAssetMutations.PlanChange(f.Account, f.Assets, [], [.. grants], new());
        using (var seed = await f.AssetsStore.PrepareGameplayChangeAsync(f.Account, f.Assets, f.Account.Selected!, seeded, default))
        {
            seed.Commit();
            f.Account = seed.ProposedAccount;
            f.Assets = seed.ProposedAssets;
        }
        await f.Reconnect(Guid.NewGuid());
        LocalItemAsset Item(uint id) => LocalItemRules.All(f.Assets).Single(r => r.Template.TemplateId == id);
        var material = Item(source);
        Check.True(material.Attributes.ExpiresAt is null && material.Template.ResourceExpiration is null);
        if (opcode == 256)
        {
            compound.Prepare([source]);
            var request = new LocalEmblemCompoundCommand(8, [new(material.Slot, source), new(material.Slot, source)]);
            LocalEmblemCompoundPlan Plan(LocalAssetsSnapshot assets, long time) =>
                LocalEmblemCompoundRules.Plan(f.Account, assets, request, compound, time, 572);
            var changed = LocalItemRules.WithItems(f.Assets, [material with { Template = material.Template with { ResourceHash = Hash } }]);
            Check.Throws<InvalidDataException>(() => Plan(changed, end - 1));
            Check.Throws<InvalidDataException>(() => Plan(f.Assets, end));
            var plan = Plan(f.Assets, end - 1);
            using (var write = await f.AssetsStore.PrepareEmblemCompoundAsync(f.Account, f.Assets, plan, default))
                write.Commit();
            await f.Reconnect(Guid.NewGuid());
            Check.True(LocalItemRules.Same(material with { Count = 2 }, Item(source)));
            var inherited = LocalItemRules.All(f.Assets).Single(i => i.Template.TemplateId != source && LocalEmblemRules.IsEmblem(i.Template));
            Check.Equal(end, inherited.Attributes.ExpiresAt!.Value);
            Check.True(inherited.Attributes.CompoundEmblemDeadline);
            return;
        }

        ICommandExecutor executor;
        SessionCommand command;
        var row = new LocalEmblemSlot(material.Slot, source, 0);
        if (opcode == 201)
        {
            executor = new LocalEmblemExecutor(f.AssetsStore, sockets, f.Executor(), () => now);
            command = new LocalEmblemCommand(9, 1, 0, AvatarTemplate().TemplateId, [row]);
        }
        else
        {
            var item = Item(gear);
            var open = LocalEquipmentSocketRules.Plan(f.Account, f.Assets,
                new(7, item.Slot, gear, Item(drill).Slot), sockets, now);
            using (var write = await f.AssetsStore.PrepareEquipmentSocketAsync(f.Account, f.Assets, open, default))
            {
                write.Commit();
                f.Account = write.ProposedAccount;
                f.Assets = write.ProposedAssets;
            }
            var embed = new LocalEquipmentEmblemCommand(8, item.Slot, gear, [row]) { TargetLocation = 0 };
            if (opcode == 907)
            {
                command = embed;
                executor = new LocalEquipmentEmblemExecutor(f.AssetsStore, sockets, f.Executor(), () => now);
            }
            else
            {
                var plan = LocalEquipmentEmblemRules.Plan(f.Account, f.Assets, embed, sockets, now);
                using var write = await f.AssetsStore.PrepareEquipmentEmblemAsync(f.Account, f.Assets, plan, default);
                write.Commit();
                f.Account = write.ProposedAccount;
                f.Assets = write.ProposedAssets;
                command = new LocalEmblemUpgradeCommand(9, item.Slot, 0, material.Slot, Item(ticket).Slot);
                executor = new LocalEmblemUpgradeExecutor(f.AssetsStore, upgrades, f.Executor(), () => now);
            }
        }
        var changedSource = LocalItemRules.WithItems(f.Assets, LocalItemRules.All(f.Assets).Select(i =>
            i.InstanceId == material.InstanceId ? i with { Template = i.Template with { ResourceHash = Hash } } : i));
        void RecheckMaterial()
        {
            switch (command)
            {
                case LocalEmblemCommand avatarRequest:
                    LocalEmblemRules.Plan(f.Account, changedSource, avatarRequest, sockets, end - 1);
                    break;
                case LocalEquipmentEmblemCommand gearRequest:
                    LocalEquipmentEmblemRules.Plan(f.Account, changedSource, gearRequest, sockets, end - 1);
                    break;
                case LocalEmblemUpgradeCommand promotion:
                    LocalEmblemUpgradeRules.Plan(f.Account, changedSource, promotion, upgrades, end - 1);
                    break;
                default:
                    throw new InvalidOperationException("Expected a socket or upgrade command");
            }
        }
        var prior = await f.ReadFactsAsync();
        now = end;
        var expired = await executor.ExecuteAsync(command, f.Context(), default);
        using (var write = expired.Prepared)
            Check.True(write is null && expired.Outcome?.Status == "Rejected", $"C{opcode} accepted old stock after its cutoff");
        Check.Throws<InvalidDataException>(RecheckMaterial);
        foreach (bool cross in new[] { true, false })
        {
            now = end - 1;
            var effect = await executor.ExecuteAsync(command, f.Context(), default);
            using var write = effect.Prepared;
            Check.True(write is not null, $"C{opcode} rejected valid old stock at admission");
            if (cross) now = end;
            var failure = write!.Commit();
            if (cross)
            {
                Check.Equal("PersistenceFailure", failure?.Outcome?.Status ?? "Committed");
                Check.Equal(prior, await f.ReadFactsAsync());
            }
            else Check.True(failure is null);
        }
        await f.Reconnect(Guid.NewGuid());
        Check.True(LocalItemRules.Same(material with { Count = opcode == 1788 ? 2u : 3u }, Item(source)));
        int embedded = opcode == 201
            ? BinaryPrimitives.ReadInt32LittleEndian(f.Account.Selected!.Gameplay.SpecialAssets.Items.Single().Avatar!.Sockets.AsSpan(2, 4))
            : BinaryPrimitives.ReadInt32LittleEndian(Item(gear).Raw119.AsSpan(61, 4));
        Check.Equal(opcode == 1788 ? 490706338 : (int)source, embedded);
        if (opcode == 1788)
            Check.True(!LocalItemRules.All(f.Assets).Any(i => i.Template.TemplateId == ticket));
    }
}

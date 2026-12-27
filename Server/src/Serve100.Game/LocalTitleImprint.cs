using System.Buffers.Binary;
using System.Collections.Immutable;

namespace Serve100.Game;

public sealed record LocalTitleImprintSelection(uint TicketId, Guid TicketInstance, Guid TitleInstance, byte Flag);
public sealed record LocalTitleImprintDefinition(LocalItemTemplate Ticket, LocalItemTemplate Title,
    LocalItemTemplate Result, LocalGiftBoxMaterial? Material, LocalItemTemplate GiftTitle, bool VillageOnly);

internal static class LocalTitleImprintRules
{
    internal static LocalPetEvolutionPlan Plan(LocalAccountSnapshot account, LocalAssetsSnapshot before,
        LocalPetEvolutionCommand request, LocalTitleImprintSelection imprint, LocalItemAsset ticket, LocalCharacter character,
        ILocalPetEvolutionCatalog catalog, long now, LocalChannelTownScene? townScene)
    {
        var recipe = catalog.GetTitleImprint(imprint.TicketId)
            ?? throw new InvalidDataException("Title imprint ticket is unavailable");
        if (request.Action != 338 || request.Argument0 != 0 || imprint.Flag != 0xff
            || recipe.VillageOnly && (townScene?.IsSeriaRoom ?? character is { Town: 38, Area: 1 })
            || ticket.InstanceId != imprint.TicketInstance || !LocalItemRules.SameBoxSourceTemplate(ticket.Template, recipe.Ticket)
            || !LocalItemQuickSlots.OpenInventory(ticket, before) || !LocalItemRules.OrdinaryUsable(ticket)
            || LocalFixedExpirationPolicy.IsExpired(ticket, now) || character.Level < ticket.Template.MinimumLevel
            || !LocalItemRules.PermitsJob(ticket.Template.UsableJobs, character.Job))
            throw new InvalidDataException("Title imprint ticket identity or qualification changed");
        var rows = LocalItemRules.All(before);
        var title = rows.SingleOrDefault(x => x.Location == 0 && x.Slot == request.Argument1);
        if (title is null || title.InstanceId != imprint.TitleInstance || request.ExpectedTargetTemplate != recipe.Title.TemplateId
            || (title.Template != recipe.Title && title.Template != recipe.GiftTitle)
            || title.Count != 1 || !LocalItemQuickSlots.OpenInventory(title, before)
            || title.Attributes.Locked || title.Attributes.Binding != 0 || title.Raw119[13] != 0
            || LocalFixedExpirationPolicy.IsExpired(title, now))
            throw new InvalidDataException("Title conversion requires the selected unlocked, unsealed inventory title");
        ImmutableArray<LocalAssetDebit> costs = [new(ticket.InstanceId, 1, ticket)];
        if (recipe.Material is { } cost)
        {
            var material = rows.SingleOrDefault(x => x.Template.TemplateId == cost.TemplateId && LocalSharedMaterialRules.IsShared(x));
            if (material is null || material.Count < cost.Count || !LocalSharedMaterialRules.Plain(material)
                || LocalFixedExpirationPolicy.IsExpired(material, now))
                throw new InvalidDataException("Title conversion requires clear cube fragments");
            costs = costs.Add(new(material.InstanceId, cost.Count, material));
        }

        // Keep the original instance and its enchantment, quality, binding and expiry.
        byte[] core = title.Raw119.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(2), recipe.Result.TemplateId);
        var changed = title with { Template = recipe.Result, Raw119 = core.ToImmutableArray() };
        var next = LocalAssetMutations.PlanChange(account, before, costs, [], new());
        next = LocalItemRules.WithItems(next, LocalItemRules.All(next).Select(x => x.InstanceId == title.InstanceId ? changed : x));
        LocalAssetsRules.Validate(next, account);
        LocalAssetCarryingRules.ValidateTransition(account, before, next);
        return new(request, now, character, next, catalog, 0, title.Slot, townScene);
    }
}

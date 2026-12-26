using System.Buffers.Binary;
using System.Collections.Immutable;

namespace Serve100.Game;

public sealed record LocalTitleImprintSelection(uint TicketId, Guid TicketInstance, Guid TitleInstance, byte Flag);
public sealed record LocalTitleImprintDefinition(LocalItemTemplate Ticket, LocalItemTemplate Title,
    LocalItemTemplate Result, uint Material, uint Count);

internal static class LocalTitleImprintRules
{
    internal static LocalPetEvolutionPlan Plan(LocalAccountSnapshot account, LocalAssetsSnapshot before,
        LocalPetEvolutionCommand request, LocalTitleImprintSelection imprint, LocalItemAsset ticket, LocalCharacter character,
        ILocalPetEvolutionCatalog catalog, long now, LocalChannelTownScene? townScene)
    {
        var recipe = catalog.GetTitleImprint(imprint.TicketId)
            ?? throw new InvalidDataException("Title imprint ticket is unavailable");
        if (request.Action != 338 || request.Argument0 != 0 || imprint.Flag != 0xff
            || ticket.InstanceId != imprint.TicketInstance || !LocalItemRules.SameBoxSourceTemplate(ticket.Template, recipe.Ticket)
            || !LocalItemQuickSlots.OpenInventory(ticket, before) || !LocalItemRules.OrdinaryUsable(ticket)
            || LocalFixedExpirationPolicy.IsExpired(ticket, now) || character.Level < ticket.Template.MinimumLevel
            || !LocalItemRules.PermitsJob(ticket.Template.UsableJobs, character.Job))
            throw new InvalidDataException("Title imprint ticket identity or qualification changed");
        var rows = LocalItemRules.All(before);
        var title = rows.SingleOrDefault(x => x.Location == 0 && x.Slot == request.Argument1);
        if (title is null || title.InstanceId != imprint.TitleInstance || request.ExpectedTargetTemplate != recipe.Title.TemplateId
            || title.Template != recipe.Title || title.Count != 1 || !LocalItemQuickSlots.OpenInventory(title, before)
            || title.Attributes.Locked || title.Attributes.Binding != 0 || LocalFixedExpirationPolicy.IsExpired(title, now))
            throw new InvalidDataException("Title imprint requires the selected unlocked inventory title");
        var material = rows.SingleOrDefault(x => x.Template.TemplateId == recipe.Material && LocalSharedMaterialRules.IsShared(x));
        if (material is null || material.Count < recipe.Count || !LocalSharedMaterialRules.Plain(material)
            || LocalFixedExpirationPolicy.IsExpired(material, now))
            throw new InvalidDataException("Title imprint requires clear cube fragments");

        // The paired titles differ only in their template identity. Keep the original
        // instance and its enchantment, quality, binding and expiry in the selected slot.
        byte[] core = title.Raw119.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(core.AsSpan(2), recipe.Result.TemplateId);
        var changed = title with { Template = recipe.Result, Raw119 = core.ToImmutableArray() };
        var next = LocalAssetMutations.PlanChange(account, before,
            [new(ticket.InstanceId, 1, ticket), new(material.InstanceId, recipe.Count, material)], [], new());
        next = LocalItemRules.WithItems(next, LocalItemRules.All(next).Select(x => x.InstanceId == title.InstanceId ? changed : x));
        LocalAssetsRules.Validate(next, account);
        LocalAssetCarryingRules.ValidateTransition(account, before, next);
        return new(request, now, character, next, catalog, 0, title.Slot, townScene);
    }
}

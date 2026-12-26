using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed partial class LocalEquipmentCraftCatalog
{
    // Both C25 and C1739 need a verified source template. The separated item
    // keeps its *recorded* option, even when it was not originally crafted.
    internal LocalItemTemplate? RegisteredOzmaFilm(LocalItemTemplate product)
    {
        var prepared = PrepareGiftOzmaFilm(product with { OzmaFilmVariants = null });
        return prepared.OzmaFilmVariants is { } variants &&
            (product.OzmaFilmVariants is null || product.OzmaFilmVariants == variants) ? prepared : null;
    }

    // 110CN [max random option enchant] selects the C variant of the registered
    // A/B/C pool. All three leaves use custom grade D. Costs such as HP loss
    // decrease from A to C, so comparing the displayed numbers would be wrong.
    internal (LocalItemTemplate Product, byte MaxOption) PrepareWorkshopOzmaFilm(LocalItemTemplate product)
    {
        if (!_resources.BudgetPolicy.IsClient110)
            throw new InvalidDataException("Ozma max-option recipes require the 110CN catalog");
        var prepared = RegisteredOzmaFilm(product);
        if (prepared?.OzmaFilmVariants is not { } variants)
            throw new InvalidDataException("Recipe output is not a registered Ozma fusion film");

        // Only the original, directly indexed pieces are recipe outputs. Use
        // their own slot-0 pool, never a pool number as the persisted leaf ID.
        var script = CraftScript(_resources.Text(OzmaEquipmentPath(product.TemplateId)));
        var lane = CraftTokens(CraftField(script, "fix custom ability"));
        if (lane is not ["0", _])
            throw new InvalidDataException("Ozma recipe requires a single fixed option pool");
        var pools = SelectionReadList(_resources.Text(OzmaOptionsList), "etc/customability/", byte.MaxValue);
        if (!pools.TryGetValue(CraftInt(lane[1], byte.MaxValue), out var path))
            throw new InvalidDataException("Ozma recipe option pool is missing");
        var leaves = SelectionReadList(_resources.Text(path), OzmaOptionsRoot, byte.MaxValue);
        var directory = path[..^4];
        bool Matches(byte key, char tier) => leaves.TryGetValue(key, out var leaf)
            && leaf.Equals($"{directory}/random_{tier}.etc", StringComparison.OrdinalIgnoreCase);
        if (!Matches(variants.First, 'A') || !Matches(variants.Second, 'B') || !Matches(variants.Third, 'C'))
            throw new InvalidDataException("Ozma recipe option pool has no verified A/B/C order");
        return (prepared, variants.Third);
    }
}

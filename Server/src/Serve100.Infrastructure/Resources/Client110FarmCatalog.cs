using System.Collections.Immutable;
using System.Text;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public static class Client110FarmCatalog
{
    public const string ItemsPath = "contents/2022/dungeonandlife/item/dungeonandlifeitem.cos";

    public static IReadOnlyDictionary<uint, Client110FarmSeed> Load(IResourceProvider resources)
    {
        ArgumentNullException.ThrowIfNull(resources);
        var text = resources is PvfResourceProvider pvf
            ? pvf.ReadText(ItemsPath, pvf.BudgetPolicy.MaxScriptBytes)
            : new UTF8Encoding(false, true).GetString(resources.Read(ItemsPath, ResourceBudgetPolicy.Client110.MaxScriptBytes));
        return Parse(text);
    }

    public static Client110FarmCatalogSnapshot Create(PvfResourceProvider provider, LocalPvfItemTemplates templates)
    {
        var seeds = Load(provider);
        var ids = seeds.Values.SelectMany(s => new[] { s.SeedId, s.ProductId }).Distinct().ToArray();
        templates.Prepare(ids);
        var resolved = ids.ToImmutableDictionary(id => id, id => templates.Get(id) is { Kind: LocalItemKind.Stackable } item
            && item.TemplateId == id ? item : throw new InvalidDataException("Unresolved farm item " + id));

        string buildings = provider.ReadText("contents/2022/dungeonandlife/town/building.cos", provider.BudgetPolicy.MaxScriptBytes);
        var landmark = buildings.Split("[building info]", StringSplitOptions.None)
            .Single(part => part.Contains("`landmark`", StringComparison.Ordinal) &&
                part.Split("[/building info]")[0].Split('\n').Any(line => line.Trim() == "[type] `landmark`"));
        var effects = ImmutableDictionary.CreateBuilder<uint, (uint Faster, uint MorePoints)>();
        foreach (string upgrade in landmark.Split("[build up]").Skip(1))
        {
            var lines = upgrade.Split("[/build up]")[0].Split('\n', StringSplitOptions.TrimEntries);
            var level = GiftResourceScript.Integers(lines.Single(l => l.StartsWith("[level]", StringComparison.Ordinal))["[level]".Length..].Trim());
            string? effect = lines.SingleOrDefault(l => l.StartsWith("[effects]", StringComparison.Ordinal));
            var values = effect is null ? new uint[] { 0, 0, 0 } : GiftResourceScript.Integers(effect["[effects]".Length..].Trim());
            if (level is not [var tier] || tier == 0 || values.Length != 3 || values[0] >= 100 || values[1] > uint.MaxValue - 60
                || !effects.TryAdd(tier, (values[0], values[1])))
                throw new InvalidDataException("Invalid 110CN fountain effects");
        }
        if (!effects.ContainsKey(1)) throw new InvalidDataException("Missing fountain levels");
        return new(seeds, resolved, effects.ToImmutable());
    }

    // This COS is plain text with inline fields. The seed ID and product ID are
    // independent of shop order. The fourth variable has no confirmed effect.
    internal static IReadOnlyDictionary<uint, Client110FarmSeed> Parse(string text)
    {
        var seeds = ImmutableDictionary.CreateBuilder<uint, Client110FarmSeed>();
        var ingredients = new HashSet<uint>();
        var items = text.TrimEnd('\0').TrimStart('\uFEFF').Split("[item]", StringSplitOptions.TrimEntries);
        if (items[0].Length != 0)
            throw new InvalidDataException("Unexpected farm catalog header");
        foreach (var item in items.Skip(1))
        {
            // Recipes are independent top-level records between some of the items.
            int end = item.IndexOf("[/item]", StringComparison.Ordinal);
            if (end < 0) throw new InvalidDataException("Incomplete farm item");
            var lines = item[..end].Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            string Field(string tag)
            {
                var matches = lines.Where(line => line.StartsWith(tag, StringComparison.Ordinal)).ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException("Missing or ambiguous farm item field " + tag);
                return matches[0][tag.Length..].Trim();
            }
            string kind = Field("[kinds]");
            if (kind is not ("`seed`" or "`ingredient`")) continue;
            if (GiftResourceScript.Integers(Field("[index]")) is not [var id] || id == 0)
                throw new InvalidDataException("Invalid farm item ID");
            if (kind == "`ingredient`")
            {
                // The 110CN catalog contains an identical repeated ingredient row.
                ingredients.Add(id);
                continue;
            }
            if (GiftResourceScript.Integers(Field("[variables]")) is not [var seconds, var yieldCount, var product, var extra]
                || GiftResourceScript.Integers(Field("[play point]")) is not [var points]
                || seconds == 0 || yieldCount == 0 || product == 0 || points == 0
                || !seeds.TryAdd(id, new(id, seconds, yieldCount, product, points, extra)))
                throw new InvalidDataException("Invalid or repeated farm seed " + id);
        }
        if (seeds.Count == 0 || seeds.Values.Any(s => !ingredients.Contains(s.ProductId) || ingredients.Contains(s.SeedId)))
            throw new InvalidDataException("Missing farm seed or unresolved harvest product");
        return seeds.ToImmutable();
    }
}

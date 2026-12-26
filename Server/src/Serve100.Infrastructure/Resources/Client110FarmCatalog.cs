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
            if (!item.EndsWith("[/item]", StringComparison.Ordinal) || item.IndexOf("[/item]", StringComparison.Ordinal) != item.Length - 7)
                throw new InvalidDataException("Incomplete farm item");
            var lines = item.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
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

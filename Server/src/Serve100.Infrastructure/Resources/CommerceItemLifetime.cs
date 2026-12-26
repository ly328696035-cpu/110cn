using System.Globalization;

namespace Serve100.Infrastructure.Resources;

internal static class CommerceItemLifetime
{
    // In 110CN the duration in a closed equipment trigger is a buff duration in
    // milliseconds. A top-level duration, unknown scope or incomplete script
    // remains an item restriction. See also LocalDungeonDropCatalog.
    internal static bool HasInstanceDuration(IReadOnlyList<GiftResourceScript.Field> fields,bool client110Equipment)
    {
        const string duration="equipment duration";
        if(!fields.Any(f=>f.Name.Equals(duration,StringComparison.OrdinalIgnoreCase)))return false;
        if(!client110Equipment)return true;
        var closes=fields.Where(f=>f.Name.StartsWith('/')).Select(f=>f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scopes=new Stack<string>();
        foreach(var field in fields)
        {
            if(field.Name.StartsWith('/'))
            {
                if(!scopes.TryPop(out var expected)||!expected.Equals(field.Name,StringComparison.OrdinalIgnoreCase))
                    return true;
                continue;
            }
            if(field.Name.Equals(duration,StringComparison.OrdinalIgnoreCase)
                &&(!(scopes.SequenceEqual(["/then"],StringComparer.OrdinalIgnoreCase)
                    ||scopes.SequenceEqual(["/then","/multiple then"],StringComparer.OrdinalIgnoreCase))
                    ||!int.TryParse(field.Value,NumberStyles.None,CultureInfo.InvariantCulture,out _)))
                return true;
            string close="/"+field.Name;
            if(closes.Contains(close))scopes.Push(close);
        }
        return scopes.Count!=0;
    }
}

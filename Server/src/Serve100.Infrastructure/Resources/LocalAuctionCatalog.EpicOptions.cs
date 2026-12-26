using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed partial class LocalAuctionCatalog
{
    // The auction dropdown is populated from the first base-level row (0, 1),
    // independently of the item's current option experience. Only the opening
    // tags distinguish the two tables in the shipped level resource.
    internal static LocalAuctionEpicOptions ReadEpicOptions(Func<string,string?> read)
    {
        const string folder="etc/newrandomoption/";
        string Required(string path)=>read(path)??throw new InvalidDataException("Auction equipment option resource unavailable");
        static int[] Numbers(string text)=>text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)
            .Select(s=>int.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out int n)?n:
                throw new InvalidDataException("Invalid auction equipment option value")).ToArray();
        var values=new Dictionary<(string Stat,int Type,int Column),int>();
        foreach(Match match in Regex.Matches(Required(folder+"randomoptionlevelinfo.etc"),
            @"\[equipment (damage|buff) info\]([^\[]+)"))
        {
            int[] table=Numbers(match.Groups[2].Value);
            if(table.Length<4||table[1] is <1 or >256||(table.Length-3)%(table[1]+1)!=0)
                throw new InvalidDataException("Malformed equipment level table");
            if(table[2]!=0)continue;
            if(table[3]!=1)throw new InvalidDataException("Missing equipment base level");
            for(int column=1;column<=table[1];column++)
                if(!values.TryAdd((match.Groups[1].Value,table[0],column),table[3+column]))
                    throw new InvalidDataException("Duplicate equipment level column");
        }
        var result=ImmutableDictionary.CreateBuilder<ushort,LocalAuctionEpicValue>();
        foreach(Match row in Regex.Matches(Required(folder+"newrandomoption.lst"),@"(\d+)\s+`([^`]+)`"))
        {
            if(!ushort.TryParse(row.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out ushort id)||id==0||result.ContainsKey(id))
                throw new InvalidDataException("Invalid auction equipment option index");
            string text=Required(folder+row.Groups[2].Value.Replace('\\','/'));
            var index=Regex.Match(text,@"\[random option level info index\]([^\[]+)");
            if(index.Success)
            {
                int[] key=Numbers(index.Groups[1].Value);
                if(key.Length!=4||!values.TryGetValue(("damage",key[0],key[1]),out int damage)
                    ||!values.TryGetValue(("buff",key[2],key[3]),out int buff))
                    throw new InvalidDataException("Unknown auction equipment option column");
                result.Add(id,new(damage,buff));
                continue;
            }
            // Earlier options embed triples. A leading version, when present,
            // must be zero here. Do not combine the 110 and base versions.
            foreach(Match inline in Regex.Matches(text,@"\[random option level info\]([^\[]+)"))
            {
                int[] data=Numbers(inline.Groups[1].Value);
                int start=data.Length%3;
                if(start==1&&data[0]!=0)continue;
                if(start>1||data.Length<start+3||data[start]!=1||result.ContainsKey(id))
                    throw new InvalidDataException("Invalid embedded equipment option levels");
                result.Add(id,new(data[start+1],data[start+2]));
            }
            if(!result.ContainsKey(id))throw new InvalidDataException("Missing auction equipment option levels");
        }
        if(result.Count==0)throw new InvalidDataException("Empty auction equipment option index");
        return new(result.ToImmutable());
    }
}

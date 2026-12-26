using System.Collections.Immutable;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed partial class LocalEquipmentCraftCatalog
{
    private ImmutableDictionary<uint,LocalRemodelUpgradeRecipe>? _remodelUpgrades;
    private ImmutableArray<uint> RemodelUpgradeTemplateIds {get;set;}=[];
    public LocalRemodelUpgradeRecipe? FindRemodelUpgrade(uint source)=>_remodelUpgrades?.GetValueOrDefault(source);

    private void PrepareRemodelUpgrades()
    {
        if(_remodelUpgrades is not null)return;
        const string path="etc/equipmentupgradesystem.etc";
        var recipes=_resources.OptionalText(path) is {} text
            ?ParseRemodelUpgrades(text,_resources.Hash(path))
            :ImmutableDictionary<uint,LocalRemodelUpgradeRecipe>.Empty;
        RemodelUpgradeTemplateIds=recipes.Values.SelectMany(r=>new[]{r.OutputId,r.Cost.MaterialId}).Distinct().ToImmutableArray();
        _remodelUpgrades=recipes;
    }

    internal static ImmutableDictionary<uint,LocalRemodelUpgradeRecipe> ParseRemodelUpgrades(string text,string hash)
    {
        if(!text.Contains("[use remodel item upgrade]",StringComparison.Ordinal))
            return ImmutableDictionary<uint,LocalRemodelUpgradeRecipe>.Empty;
        var script=CraftScript(text);
        var groups=SelectionContainers(script.Fields,"group",false)
            .Where(fields=>fields.Any(f=>f.Name=="use remodel item upgrade")).ToArray();
        if(groups.Length==0)return ImmutableDictionary<uint,LocalRemodelUpgradeRecipe>.Empty;
        if(groups.Length!=1||hash.Length!=64)throw new InvalidDataException("Ambiguous remodel upgrade group");
        var group=groups[0];
        if(group.Count!=7||SelectionField(group,"index").Trim()!="5"||
            new[]{"use remodel item upgrade","inherit ability","copy seal","copy amalgamation","/need item"}.Any(tag=>SelectionField(group,tag).Length!=0))
            throw new InvalidDataException("Unsupported remodel upgrade inheritance or payment flags");
        var amounts=CraftTokens(SelectionField(group,"need item"));
        if(amounts.Length!=4||amounts[2]!="0")throw new InvalidDataException("Invalid remodel upgrade price");
        uint material=(uint)CraftInt(amounts[0],int.MaxValue),count=(uint)CraftInt(amounts[1],int.MaxValue);
        int gold=CraftInt(amounts[3],int.MaxValue);
        if(material==0||count==0||gold==0)throw new InvalidDataException("Missing remodel upgrade price");
        var cost=new LocalEquipmentCraftQuote(gold,material,count,0,1,0,ImmutableDictionary<uint,uint>.Empty){ResourceHash=hash};
        var values=CraftTokens(CraftField(script,"upgrade item list"));
        var recipes=ImmutableDictionary.CreateBuilder<uint,LocalRemodelUpgradeRecipe>();
        var outputs=new HashSet<uint>();
        // Every row starts with group, source and the number of output templates.
        // Other groups have variable fan-out and must not be read as fixed tuples.
        for(int i=0;i<values.Length;)
        {
            if(values.Length-i<3)throw new InvalidDataException("Truncated equipment upgrade mapping");
            int kind=CraftInt(values[i++],255);
            uint source=(uint)CraftInt(values[i++],int.MaxValue);
            int n=CraftInt(values[i++],255);
            if(kind==0||source==0||n==0||n>values.Length-i)throw new InvalidDataException("Invalid equipment upgrade mapping");
            if(kind==5)
            {
                uint output=(uint)CraftInt(values[i],int.MaxValue);
                if(n!=1||output==0||source==output||!outputs.Add(output)||!recipes.TryAdd(source,new(source,output,cost)))
                    throw new InvalidDataException("Ambiguous remodel upgrade mapping");
            }
            i+=n;
        }
        if(recipes.Count==0||recipes.Keys.Any(outputs.Contains))throw new InvalidDataException("Missing or chained remodel upgrade mapping");
        return recipes.ToImmutable();
    }
}

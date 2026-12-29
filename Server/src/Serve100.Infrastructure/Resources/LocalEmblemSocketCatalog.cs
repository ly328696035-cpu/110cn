using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

// Reads the native worn-slot socket declaration shared with the client ETC set.
public sealed partial class LocalEmblemSocketCatalog(PvfResourceProvider provider):ILocalEmblemCatalog
{
    private const string SocketTypesPath="etc/chn_equipmentsockettypelist.etc";
    private static readonly ImmutableDictionary<string,ushort> WornSlots=new Dictionary<string,ushort>(StringComparer.OrdinalIgnoreCase)
    {
        ["coat"]=14,["shoulder"]=15,["pants"]=16,["shoes"]=17,["waist"]=18,
        ["amulet"]=19,["wrist"]=20,["ring"]=21,["support"]=22,["magic stone"]=23
    }.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
    private readonly CommerceResourceTexts _resources=new(provider);
    private readonly object _gate=new();
    private ImmutableDictionary<ushort,ImmutableArray<ushort>>? _socketTypes;
    private ResourceIndex? _stackableIndex;
    private readonly record struct EmblemResource(ushort Color,string? Hash,Lazy<long?>? Expiration);
    private readonly Dictionary<uint,EmblemResource> _emblems=[];
    public ImmutableArray<ushort> EquipmentSocketTypes(ushort wornSlot)
    {
        lock(_gate)
        {
            _socketTypes??=Load();
            return _socketTypes.TryGetValue(wornSlot,out var types)?types:ImmutableArray<ushort>.Empty;
        }
    }
    public int EmblemColor(uint templateId)=>ReadEmblem(templateId).Color;
    public long? EmblemResourceDate(LocalItemTemplate template)
    {
        if(!provider.BudgetPolicy.IsClient110||!LocalEmblemRules.IsEmblem(template))return null;
        var resource=ReadEmblem(template.TemplateId);
        if(resource.Expiration is null)return null;
        if(resource.Hash!=template.ResourceHash)throw new InvalidDataException("Dated emblem resource identity changed");
        return resource.Expiration.Value;
    }
    private EmblemResource ReadEmblem(uint templateId)
    {
        if(templateId==0)return default;
        lock(_gate)
        {
            if(_emblems.TryGetValue(templateId,out var known))return known;
            _stackableIndex??=provider.ReadCommerceIndex("stackable");
            EmblemResource result=default;
            if(_stackableIndex.Entries.TryGetValue(templateId,out string? path))
            {
                var script=new GiftResourceScript(_resources.Text(path));
                if(Regex.IsMatch(script.Section("stackable type"),@"\A`\[avatar emblem\]`\s+\d+\z"))
                {
                    var date=provider.BudgetPolicy.IsClient110?script.Section("expiration date"):"";
                    result=new(EmblemMask(script),date.Length>0?_resources.Hash(path):null,
                        date.Length>0?new Lazy<long?>(()=>LocalPvfGiftItemTemplates.Expiration(date)):null);
                }
            }
            return _emblems[templateId]=result;
        }
    }
    private static ushort EmblemMask(GiftResourceScript script)
    {
        ushort mask=0;
        foreach(var field in script.Fields.Where(field=>field.Name=="avatar emblem target type"))
        {
            var colors=Regex.Match(field.Value,@"\A\s*(?:`\[(?<color>[ABCDSM]) socket\]`\s*)+\z",RegexOptions.CultureInvariant);
            if(!colors.Success)return 0;
            foreach(Capture color in colors.Groups["color"].Captures)mask|=ColorBit(color.Value);
        }
        return mask;
    }
    private ImmutableDictionary<ushort,ImmutableArray<ushort>> Load()
    {
        string text=_resources.Text(SocketTypesPath);
        var builder=ImmutableDictionary.CreateBuilder<ushort,ImmutableArray<ushort>>();
        foreach(Match block in Regex.Matches(text,@"\[equipment type\](?<body>[\s\S]*?)\[/socket(?:\s+info)?\]",RegexOptions.IgnoreCase))
        {
            var label=Regex.Match(block.Groups["body"].Value,@"`\[(?<label>[^\]]+)\]`");
            if(!label.Success)throw new InvalidDataException("Emblem socket type list declares an unlabeled equipment");
            if(!WornSlots.TryGetValue(label.Groups["label"].Value.Trim(),out ushort slot))
                throw new InvalidDataException("Emblem socket type list declares an unknown worn slot");
            var sockets=ImmutableArray.CreateBuilder<ushort>();
            foreach(Match entry in Regex.Matches(block.Groups["body"].Value,@"`\[(?<color>[A-DS]) socket\]`",RegexOptions.IgnoreCase))
                sockets.Add(ColorBit(entry.Groups["color"].Value));
            if(sockets.Count is <1 or >2||!builder.TryAdd(slot,sockets.ToImmutable()))
                throw new InvalidDataException("Emblem socket type list declares an unsupported or duplicate slot layout");
        }
        if(builder.Count==0)throw new InvalidDataException("Emblem socket type list is empty");
        return builder.ToImmutable();
    }
    private static ushort ColorBit(string color)=>color.ToUpperInvariant() switch
    {
        "A"=>1,"B"=>2,"C"=>4,"D"=>8,"S"=>16,"M"=>0xFFEF,
        _=>throw new InvalidDataException("Emblem socket type list declares an unknown color")
    };
}

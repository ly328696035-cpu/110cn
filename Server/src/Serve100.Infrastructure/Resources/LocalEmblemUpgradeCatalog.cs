using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

// etc/brightemblem_chn.etc declares destination first, followed by all source aliases.
public sealed class LocalEmblemUpgradeCatalog(PvfResourceProvider provider,LocalEmblemSocketCatalog sockets):ILocalEmblemUpgradeCatalog
{
    public const string SourcePath="etc/brightemblem_chn.etc";
    public const uint TicketTemplate=LocalEmblemUpgradeRules.TicketTemplate;
    private const uint FlashTicket=490713482;
    private readonly Lazy<LocalItemTemplate?> _flash=new(()=>ReadFlashTicket(provider));
    private readonly IReadOnlyDictionary<uint,uint> _destinations=ParseText(provider.ReadText(SourcePath,1024*1024));
    public int MappingCount=>_destinations.Count;
    public bool TryResolve(uint embedded,uint material,out uint destination)
    {
        destination=0;
        if(!_destinations.TryGetValue(embedded,out uint first)||!_destinations.TryGetValue(material,out uint second)||first!=second)
            return false;
        destination=first;return true;
    }
    public int EmblemColor(uint template)=>sockets.EmblemColor(template);
    public long? EmblemResourceDate(LocalItemTemplate template)=>sockets.EmblemResourceDate(template);
    public ImmutableArray<ushort> EquipmentSocketTypes(ushort wornSlot)=>sockets.EquipmentSocketTypes(wornSlot);
    public bool IsTicket(uint template)=>template==TicketTemplate||template==FlashTicket&&_flash.Value is not null;

    public bool TryUpgradeTicket(LocalItemTemplate template,out long? deadline)
    {
        deadline=LocalFixedExpirationPolicy.EffectiveResourceExpiration(template);
        if(template.TemplateId==TicketTemplate)return true;
        if(template.TemplateId!=FlashTicket||_flash.Value is not {} expected
            ||template.ResourceExpiration is {} savedEnd&&savedEnd!=expected.ResourceExpiration)return false;
        deadline=LocalFixedExpirationPolicy.EffectiveResourceExpiration(expected);
        return LocalItemRules.SameBoxSourceTemplate(template with {ResourceExpiration=expected.ResourceExpiration},expected);
    }

    private static LocalItemTemplate? ReadFlashTicket(PvfResourceProvider provider)
    {
        if(!provider.BudgetPolicy.IsClient110)return null;
        var resources=new CommerceResourceTexts(provider);
        if(resources.TryResolve("stackable",FlashTicket) is not {} path)return null;
        var text=resources.Text(path);
        var script=new GiftResourceScript(text);
        if(script.Section("stackable type")!="`[etc]` 0"||script.Section("action type")!="`[bright emblem upgrade]`"
            ||script.Section("action usable place")!="`[village]` `[seria room]` `[dont use assult]`"
            ||script.Section("attach type")!="`[account]`"||script.Section("usable job")!="`[all]`"
            ||script.Section("minimum level")!="1"
            ||script.Fields.Count(f=>f is {Name:"/action type",Value:""})!=1
            ||script.Fields.Count(f=>f is {Name:"/action usable place",Value:""})!=1
            ||script.Fields.Any(f=>f.Name is not ("name" or "explain" or "flavor text" or "grade" or "rarity"
                or "usable job" or "/usable job" or "attach type" or "minimum level" or "price" or "value" or "icon"
                or "stackable type" or "move wav" or "string data" or "/string data" or "expiration date"
                or "action type" or "/action type" or "action usable place" or "/action usable place")))return null;
        var end=LocalPvfGiftItemTemplates.Expiration(script.Section("expiration date"));
        if(end is null)return null;
        var item=LocalPvfGiftItemTemplates.Parse(FlashTicket,false,text,resources.Hash(path));
        return item with {ResourceExpiration=end};
    }
    public static IReadOnlyDictionary<uint,uint> ParseText(string text)
    {
        var section=Regex.Match(text,@"\[bright emblem info\](?<body>[\s\S]*?)\[/bright emblem info\]",RegexOptions.IgnoreCase);
        if(!section.Success)throw new InvalidDataException("Bright emblem upgrade resource has no info block");
        if(Regex.Replace(section.Groups["body"].Value,@"\d+|\s+","").Length!=0)
            throw new InvalidDataException("Bright emblem upgrade resource has unsupported tokens");
        var values=Regex.Matches(section.Groups["body"].Value,@"\d+").Select(match=>checked((uint)uint.Parse(match.Value))).ToArray();
        var destinations=new Dictionary<uint,uint>();int at=0,groups=0;
        while(at<values.Length)
        {
            if(values.Length-at<2)throw new InvalidDataException("Bright emblem upgrade group is truncated");
            uint count=values[at++],destination=values[at++];
            if(count is 0 or >256||destination==0||count>values.Length-at)
                throw new InvalidDataException("Bright emblem upgrade group is invalid");
            for(uint i=0;i<count;i++)
            {
                uint source=values[at++];
                if(source==0||source==destination||!destinations.TryAdd(source,destination))
                    throw new InvalidDataException("Bright emblem upgrade source is invalid or repeated");
            }
            groups++;
        }
        if(groups==0||groups>256||destinations.Count==0)
            throw new InvalidDataException("Bright emblem upgrade catalog is empty or exceeds its bound");
        return destinations;
    }
}


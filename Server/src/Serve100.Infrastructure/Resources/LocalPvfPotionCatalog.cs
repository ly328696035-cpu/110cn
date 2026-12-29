using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;
using Serve100.Game;

namespace Serve100.Infrastructure.Resources;

public sealed partial class LocalPvfPotionCatalog(Func<uint,bool>? hasApc=null) : ILocalPotionCatalog
{
    private ImmutableDictionary<uint,LocalPotionDefinition> _definitions=ImmutableDictionary<uint,LocalPotionDefinition>.Empty;
    private static readonly HashSet<string> Allowed=new(StringComparer.Ordinal)
    {
        "name","name2","explain","basic explain","flavor text","grade","rarity","usable job","/usable job",
        "attach type","minimum level","maximum level","weight","price","value","icon","field image","stackable type",
        "item group name","move wav","stack limit","hp recovery","mp recovery","active status recovery","cool time","cooltime group",
        "stat change","/stat change","stat change duration",
        "summon apc","expert type","sub type","icon mark","usable expired item",
        "expiration date","usable period","daily delete item","weekly delete item",
        "impossible contents","/impossible contents","item category","/item category"
    };
    private static readonly HashSet<string> OculusPermissions=new(StringComparer.Ordinal)
    {
        "weekly delete item","action usable place","/action usable place","action usable dungeon","/action usable dungeon",
        "impossible contents","/impossible contents"
    };
    private static readonly ImmutableHashSet<uint> OculusNormalDungeons=ImmutableHashSet.Create(100000007u,100002669u);
    private static readonly ImmutableHashSet<uint> OculusGuideDungeons=ImmutableHashSet.Create(400000389u);
    internal static bool IsOculusRecovery(uint id)=>id is 10312870 or 490015880;
    internal static bool IsOculusStat(uint id)=>LocalPotionRules.OculusStats(id) is not null;
    internal static bool IsOculusPotion(uint id)=>IsOculusRecovery(id)||IsOculusStat(id);
    public LocalPotionDefinition? GetPotion(uint template)=>_definitions.GetValueOrDefault(template);
    public bool Prepare(LocalItemTemplate template,string definition,bool isClient110=false)
    {
        if(template.Kind!=LocalItemKind.Stackable||template.FirstBagSlot!=65)return false;
        LocalPotionDefinition parsed;
        try{parsed=Parse(template,definition,isClient110);}catch(InvalidDataException){return false;}
        if(parsed.NativeApcSummon is {} summon&&LocalPotionNativeApcSummon.IsCraftedOrGuildDoll(template.TemplateId)
            &&hasApc?.Invoke(summon.ActorCode)!=true)return false;
        if(_definitions.TryGetValue(template.TemplateId,out var old)
            &&(!old.ExcludedDungeons.SetEquals(parsed.ExcludedDungeons)||old!=(parsed with {ExcludedDungeons=old.ExcludedDungeons})))
            throw new InvalidDataException("Prepared potion resource changed during catalog preparation");
        _definitions=_definitions.SetItem(template.TemplateId,parsed);return true;
    }
    private static readonly HashSet<string> Client110ExtraAllowed=new(StringComparer.Ordinal)
    {
        "icon marks","/icon marks","action usable place","/action usable place",
        "cooltime maintenance","fatiguetime monthly delete","hide booster info",
        "effect maintenance","/effect maintenance","appendage group","/appendage group",
        "hide stat change","use effect explain","quick slot auto use item"
    };
    public static LocalPotionDefinition Parse(LocalItemTemplate template,string definition,bool isClient110=false)
    {
        if(template.TemplateId==LocalPotionRules.ArbitratorGaugePotion)
        {
            if(!isClient110)throw new InvalidDataException("Arbitrator gauge potion requires the 110CN resource");
            return ArbitratorGaugePotion(template,definition);
        }
        if(template.TemplateId==LocalPotionRules.WatcherGaugeBox)return WatcherGaugeBox(template,definition);
        if(LocalPrionPotionRules.IsItem(template.TemplateId))return PrionPotion(template,definition);
        if(LocalWisdomBuffPotionRules.IsItem(template.TemplateId))return WisdomBuffPotion(template,definition);
        if(LocalAlchemistPotionRules.IsItem(template.TemplateId))return AlchemistPotion(template,definition);
        if(template.TemplateId==LocalDungeonMerchantSummons.Item)return DelilahPotion(template,definition);
        if(!LocalItemRules.ValidTemplate(template)||template.Kind!=LocalItemKind.Stackable||template.FirstBagSlot!=65)
            throw new InvalidDataException("Potion requires a valid ordinary consumable template");
        var script=new GiftResourceScript(definition);
        var guildDoll=LocalGuildDollRule.Find(template.TemplateId);
        if(guildDoll is not null)
        {
            if(!isClient110)throw new InvalidDataException("Guild dolls require the 110CN resource");
            RequireGuildDoll(script,template,guildDoll);
        }
        if(isClient110&&script.Section("action type").Trim()=="`[outrage of storm add reward count]`"
            &&script.Section("stackable type").Trim() is ("`[waste]` 0" or "`[etc]` 0"))
        {
            string normalized=LocalPvfItemTemplates.NormalizeGmFields(definition);
            var acquired=LocalPvfGiftItemTemplates.ParseGiftBoxAcquisition(template.TemplateId,false,normalized,template.ResourceHash,null,isClient110:true);
            if(!LocalItemRules.ValidTemplate(template)||!LocalItemRules.SameBoxSourceTemplate(template,acquired))
                throw new InvalidDataException("Storm's Wrath extra entry ticket differs from its PVF acquisition template");
            return new(template.TemplateId,template.ResourceHash,acquired.MinimumLevel,255,acquired.UsableJobs,null,null,0,null)
                {AcquisitionTemplate=acquired,StormWrathWeeklyReset=true,Client110TownOnly=true};
        }
        if(TryParseOwlPotion(template,definition,script,isClient110) is {} owl)return owl;
        if(isClient110&&template.TemplateId is 10333719 or 10332385)
        {
            // The two shop variants have the same native effect. Expiry remains an inventory rule.
            string Normalized(string name)=>Regex.Replace(script.Section(name),@"\s+"," ");
            if(script.Fields.GroupBy(f=>f.Name).Any(g=>g.Count()!=1)
                ||script.Fields.Any(f=>f.Name is not ("name" or "grade" or "rarity" or "usable job" or "/usable job"
                or "attach type" or "minimum level" or "cool time" or "icon" or "icon marks" or "/icon marks"
                or "field image" or "stackable type" or "item group name" or "move wav" or "cooltime maintenance"
                or "effect maintenance" or "stat change" or "/stat change" or "stat change duration"
                or "action usable place" or "/action usable place" or "purchase limit" or "/purchase limit"
                or "need material" or "/need material" or "fatiguetime monthly delete"))
                ||script.Fields.Any(f=>f.Name=="fatiguetime monthly delete"
                    &&(template.TemplateId!=10332385||f.Value.Length!=0))
                ||!script.Fields.Any(f=>f is {Name:"/stat change",Value:""})
                ||!script.Fields.Any(f=>f is {Name:"/action usable place",Value:""})
                ||Normalized("attach type")!="`[account]`"||Normalized("stackable type")!="`[town status potion]` 0"
                ||Normalized("usable job")!="`[all]`"
                ||Normalized("minimum level")!="1"||Normalized("cool time")!="600000"
                ||Normalized("cooltime maintenance")!="1 1 1"||Normalized("effect maintenance")!="1 1 1 0"
                ||Normalized("stat change")!="`%` 60 `village moving speed`"||Normalized("stat change duration")!="600000 `myself`"
                ||Normalized("action usable place")!="`[village]` `[seria room]`")
                throw new InvalidDataException("Town speed potion has unsupported effects or use conditions");
            return new(template.TemplateId,template.ResourceHash,1,255,template.UsableJobs,null,null,600000,null)
                {Client110ClientEffect=true,Client110TownOnly=true,KeepCooldownOnRevival=true,KeepCooldownOnDungeonReturn=true};
        }
        if(isClient110&&Regex.IsMatch(script.Section("stackable type").Trim(),@"^`\[expert town potion\]`\s+0$"))
        {
            // Fatigue is server-owned. A C44 client-effect receipt would spend the bottle without restoring it.
            if(script.Fields.Any(f=>f.Name=="action type"&&f.Value.TrimStart().StartsWith("`[add fatigue]`",StringComparison.Ordinal)))
                throw new InvalidDataException("Fatigue items require the dedicated C507 action");
            uint ReadNum(string fieldName,uint def,uint max=uint.MaxValue)
            {
                var matches=script.Fields.Where(f=>f.Name==fieldName).ToArray();
                if(matches.Length==0)return def;
                return uint.TryParse(matches[^1].Value.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out uint val)&&val<=max
                    ?val:throw new InvalidDataException("Invalid 110CN town potion numeric field: "+fieldName);
            }
            byte minLv=checked((byte)Math.Max(1u,ReadNum("minimum level",template.MinimumLevel,255)));
            byte maxLv=checked((byte)ReadNum("maximum level",255,255));
            if(maxLv<minLv)throw new InvalidDataException("110CN town potion level range is invalid");
            uint cd=ReadNum("cool time",1000,int.MaxValue);
            uint? cdGroup=script.Fields.Any(f=>f.Name=="cooltime group")?ReadNum("cooltime group",0):null;
            var (townKeepOnRevival,townKeepOnReturn)=ParseCooltimeMaintenance(script);
            return new(template.TemplateId,template.ResourceHash,minLv,maxLv,template.UsableJobs,null,null,cd,cdGroup)
                {Client110ClientEffect=true,Client110TownOnly=true,KeepCooldownOnRevival=townKeepOnRevival,KeepCooldownOnDungeonReturn=townKeepOnReturn};
        }
        if(isClient110&&TryParseElementAttack(template,script) is {} elementAttack)return elementAttack;
        if(isClient110&&TryParseThrowItem(template,script) is {} throwItem)return throwItem;
        if(isClient110&&script.Section("stackable type").Trim()=="`[unlimited waste]` 0"
            &&!script.Fields.Any(f=>f.Name is "action type" or "summon apc" or "summon npc")
            // 无限药剂直售时，材料兑换仅影响商店扣款，不参与使用效果。
            &&script.Fields.All(f=>Allowed.Contains(f.Name)||Client110ExtraAllowed.Contains(f.Name)
                ||f.Name is "need material" or "/need material")
            &&script.Section("item category") is ("" or "`event`")
            &&script.Section("impossible contents") is ("" or "`gift`" or "`ban redeemitem`"))
        {
            uint ReadUnlimitedNum(string fieldName,uint def,uint max=uint.MaxValue)
            {
                var matches=script.Fields.Where(f=>f.Name==fieldName).ToArray();
                if(matches.Length==0)return def;
                return uint.TryParse(matches[^1].Value.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out uint val)&&val<=max
                    ?val:throw new InvalidDataException("Invalid 110CN unlimited potion numeric field: "+fieldName);
            }
            byte minLv=checked((byte)Math.Max(1u,ReadUnlimitedNum("minimum level",template.MinimumLevel,255)));
            byte maxLv=checked((byte)ReadUnlimitedNum("maximum level",255,255));
            if(maxLv<minLv)throw new InvalidDataException("110CN unlimited potion level range is invalid");
            uint cd=ReadUnlimitedNum("cool time",0,int.MaxValue);
            uint? cdGroup=script.Fields.Any(f=>f.Name=="cooltime group")?ReadUnlimitedNum("cooltime group",0):null;
            var (unlimKeepOnRevival,unlimKeepOnReturn)=ParseCooltimeMaintenance(script);
            // Only the verified automatic roar has a slot-bound effect. Other unlimited items
            // (including owls) still need the original count projected after use.
            bool quickSlotRoar=template.TemplateId==490714196&&cd==60000&&cdGroup==14
                &&script.Section("quick slot auto use item")=="1 1"&&script.Section("appendage group")=="6"
                &&script.Section("stat change duration")=="60000 `myself`"
                &&Regex.Replace(script.Section("stat change"),@"\s+"," ")=="`%` 12 `physical attack bonus` `%` 12 `magical attack bonus`";
            return new(template.TemplateId,template.ResourceHash,minLv,maxLv,template.UsableJobs,null,null,cd,cdGroup)
                {Client110ClientEffect=true,PreserveStack=true,Client110QuickSlotRoar=quickSlotRoar,
                    KeepCooldownOnRevival=unlimKeepOnRevival,KeepCooldownOnDungeonReturn=unlimKeepOnReturn};
        }
        bool nativePercent=template.TemplateId is 1085 or 6500 or 6501;
        // Finish-point price belongs to acquisition; the verified native use
        // callback for these two built-in recovery sources does not charge it.
        bool finishPrice=template.TemplateId is 6500 or 6501
            &&script.Section("finish point price")==(template.TemplateId==6500?"30":"20");
        var oculusStats=LocalPotionRules.OculusStats(template.TemplateId);
        bool oculus=IsOculusPotion(template.TemplateId),oculusStat=oculusStats is not null;
        var raid=isClient110?LocalRaidPotionRule.Find(template.TemplateId):null;
        bool ilrustrea=isClient110&&LocalIlrustreaPotionRule.Applies(template.TemplateId);
        if(ilrustrea)
        {
            RequireClosedBlock(script,"usable channel kind name");
            if(script.Section("usable channel kind name")!="`[ilrustrea]`"||script.Section("attach type")!="`[account]`"
                ||script.Section("item group name")!="`potion`"||script.Section("usable job")!="`[all]`"
                ||script.Section("stackable type")!=(template.TemplateId==490019769?"`[waste]` 4":"`[waste]` 0"))
                throw new InvalidDataException("Ilrustrea supply requires its complete channel and item type");
        }
        var maps=raid?.Dungeons??(isClient110?LocalPotionRules.ShopPotionMaps(template.TemplateId):null);
        if(maps is not null)RequireDungeonList(script,raid?.DeclaredDungeons??maps);
        bool siroco=isClient110&&template.TemplateId==LocalRaidPotionRule.SirocoRecovery;
        if(siroco&&(script.Fields.Count(f=>f.Name=="enchant")!=1||script.Section("enchant").Length!=0))
            throw new InvalidDataException("Siroco recovery requires its single empty enchant marker");
        bool dungeonOnly=guildDoll is not null;
        if(isClient110&&!oculus&&script.Fields.Any(f=>f.Name is "action usable place" or "/action usable place"))
        {
            RequireClosedBlock(script,"action usable place");
            if(script.Section("action usable place")!="`[dungeon]`")
                throw new InvalidDataException("Ordinary potion has unsupported use locations");
            dungeonOnly=true;
        }
        if(raid is not null)
        {
            if(!dungeonOnly
                ||script.Section("attach type")!="`[account]`"||script.Section("usable job")!="`[all]`"
                ||!Regex.IsMatch(script.Section("stackable type"),@"^`\[waste\]`\s+0$")||script.Section("item group name")!="`potion`"
                ||script.Section("weekly delete item")!="6"||script.Section("impossible contents")!="`ban redeemitem`"
                ||script.Section("stack limit")!=raid.StackLimit.ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException("Raid potion differs from its exact acquisition or map list");
        }
        bool materialExchange=isClient110&&!oculus&&!nativePercent&&template.TemplateId!=8
            &&script.Fields.Any(f=>f.Name is "need material" or "/need material");
        if(materialExchange&&guildDoll is null)
        {
            // 兑换材料仅供商店计价。人偶另需完整的公会条件和召唤资源。
            RequireExchange(script,template.TemplateId);
            if(script.Fields.Any(f=>f.Name is "summon apc" or "expert type" or "quick slot auto use item"
                or "effect maintenance" or "/effect maintenance"))
                throw new InvalidDataException("Exchange potion requires ordinary self-use effects");
        }
        if(raid is null&&maps is not null)
        {
            // The Lost Land merchant potions have a map list without an action-place block.
            if(!LocalPotionRules.LostLandRecovery(template.TemplateId)||!materialExchange
                ||script.Section("minimum level").Length==0||script.Section("maximum level").Length==0
                ||script.Section("cool time")!="10000"||script.Section("cooltime group")!="0"
                ||script.Section("attach type")!="`[trade]`"||script.Section("item group name")!="`potion`"
                ||!Regex.IsMatch(script.Section("stackable type"),@"^`\[waste\]`\s+0$")
                ||script.Fields.Any(f=>f.Name is "stat change" or "active status recovery"))
                throw new InvalidDataException("Lost Land recovery requires its complete level, exchange and use conditions");
            dungeonOnly=true;
        }
        var excluded=ImmutableHashSet<uint>.Empty;
        string category=oculus?"":PotionCategory(script,isClient110);
        if(isClient110&&!oculus&&category=="`disible limit dungeon`")
        {
            if(script.Fields.Count(f=>f.Name=="limit dungeon")!=1||script.Fields.Count(f=>f.Name=="/limit dungeon")!=1
                ||script.Section("/limit dungeon").Length!=0)
                throw new InvalidDataException("Incomplete potion dungeon exclusions");
            var ids=GiftResourceScript.Integers(script.Section("limit dungeon"));
            excluded=ids.ToImmutableHashSet();
            if(excluded.IsEmpty||excluded.Count!=ids.Length||excluded.Contains(0)||excluded.Contains(uint.MaxValue))
                throw new InvalidDataException("Invalid potion dungeon exclusions");
        }
        if(script.Fields.Any(f=>!Allowed.Contains(f.Name)&&!(isClient110&&Client110ExtraAllowed.Contains(f.Name))&&!(finishPrice&&f.Name=="finish point price")&&!(oculus&&OculusPermissions.Contains(f.Name))
            &&!(materialExchange&&f.Name is "need material" or "/need material")
            &&!(guildDoll is not null&&f.Name is "purchase limit" or "/purchase limit" or "action usable condition")
            &&!(siroco&&f.Name=="enchant")
            &&!(ilrustrea&&f.Name is "usable channel kind name" or "/usable channel kind name")
            &&!(maps is not null&&f.Name is "action usable dungeon" or "/action usable dungeon")
            &&!(!excluded.IsEmpty&&f.Name is "limit dungeon" or "/limit dungeon")
            &&!(oculusStat&&f.Name is "stat change" or "/stat change" or "stat change duration")))
            throw new InvalidDataException("Potion has unsupported extra effects or use permissions");
        var dungeons=maps??ImmutableHashSet<uint>.Empty;
        if(oculus)
        {
            string White(string name)=>Regex.Replace(script.Section(name).Trim(),@"\s+"," ");
            bool normal=template.TemplateId is 10312870 or 10313330 or 10313331 or 10313949;
            // The matched guide movement potion alone omits this block.
            // Pin absence for that exact ID instead of making the permission optional.
            bool banRedeem=template.TemplateId!=490015883;
            string expected=normal?"100000007 100002669":"400000389";
            if(!template.PvfGiftItem||template.WeeklyDeletionDay!=4||White("weekly delete item")!="4"
                ||White("action usable place")!="`[dungeon]`"||White("action usable dungeon")!=expected
                ||(banRedeem?White("impossible contents")!="`ban redeemitem`":script.Fields.Any(f=>f.Name is "impossible contents" or "/impossible contents"))
                ||White("attach type")!="`[account]`"
                ||White("stackable type")!=(oculusStat?"`[waste]` 1":"`[waste]` 0"))
                throw new InvalidDataException("Oculus potion has different acquisition or dungeon permissions");
            dungeons=normal?OculusNormalDungeons:OculusGuideDungeons;
            if(oculusStat)
            {
                // This closed grammar belongs only to the six matched C44 items.
                // Unknown waste1 effects and the powder's action197 stay excluded.
                foreach(string name in new[]{"usable job","stat change","action usable place","action usable dungeon","impossible contents"})
                {
                    if(name=="impossible contents"&&!banRedeem)continue;
                    RequireClosedBlock(script,name);
                }
                string effect=template.TemplateId switch
                {
                    10313330 or 490015881=>"`+` 20 `jump power`",
                    10313331 or 490015882=>"`+` 150 `attack speed` `+` 150 `move speed`",
                    _=>"`+` 180 `move speed`"
                };
                if(White("stat change")!=effect||White("stat change duration")!=oculusStats!.DurationMilliseconds.ToString(CultureInfo.InvariantCulture)+" `myself`"
                    ||White("usable job")!="`[all]`"||template.UsableJobs!=ushort.MaxValue
                    ||template.StackLimit!=5||White("stack limit")!="5"||template.DailyDeletion
                    ||template.RelativeLifetimeSeconds!=0||template.ResourceExpiration is not null
                    ||script.Fields.Any(f=>f.Name is "hp recovery" or "mp recovery"))
                    throw new InvalidDataException("Native stat potion differs from its matched raw values, self duration or acquisition policy");
            }
        }
        else
        {
        foreach(string field in new[]{"impossible contents","stat change"})
        {
            int opens=script.Fields.Count(f=>f.Name==field),closes=script.Fields.Count(f=>f.Name=="/"+field);
            if(opens!=closes||opens>1||script.Section("/"+field).Length!=0)
                throw new InvalidDataException("Potion metadata block is incomplete or repeated: "+field);
        }
        // These are acquisition/transfer metadata, not additional healing effects.
        // Content restrictions that name dungeons, channels or other unknown uses
        // must not be discarded merely because an item also restores HP/MP.
        if(script.Section("impossible contents") is not ("" or "`gift`" or "`ban redeemitem`")
            ||excluded.IsEmpty&&(isClient110?category is not ("" or "`event`"):category.Length!=0))
            throw new InvalidDataException("Potion has unsupported content or category restrictions");
        if(script.Fields.Any(f=>f.Name is "expiration date" or "usable period" or "daily delete item" or "weekly delete item"))
        {
            var acquired=LocalPvfGiftItemTemplates.Parse(template.TemplateId,false,definition,template.ResourceHash);
            if(!template.PvfGiftItem||template.ResourceExpiration!=acquired.ResourceExpiration
                ||template.RelativeLifetimeSeconds!=acquired.RelativeLifetimeSeconds||template.DailyDeletion!=acquired.DailyDeletion
                ||template.WeeklyDeletionDay!=acquired.WeeklyDeletionDay)
                throw new InvalidDataException("Potion lifetime differs from its complete acquisition template");
        }
        }
        string stackType=script.Section("stackable type"),itemGroup=script.Section("item group name");
        bool additive4=isClient110&&Regex.IsMatch(stackType,@"^`\[waste\]`\s+4$");
        bool element=additive4&&LocalPotionRules.ElementalResistance(template.TemplateId) is not null;
        bool food=isClient110&&itemGroup is "`food`" or "`animal stuff`" or "`food etc`";
        // Food is an inventory group. Only complete, ordinary self effects qualify for C44.
        if(food&&(nativePercent||template.TemplateId==8||oculus||!Regex.IsMatch(stackType,@"^`\[waste\]`\s+[014]$")
            ||script.Fields.Any(f=>f.Name is "active status recovery" or "expert type" or "summon apc"
                or "effect maintenance" or "/effect maintenance" or "quick slot auto use item" or "/appendage group")
            ||script.Fields.Any(f=>f.Name=="appendage group")&&script.Section("appendage group")!="0"))
            throw new InvalidDataException("Food requires ordinary self recovery or timed stat changes");
        if(!Regex.IsMatch(stackType,isClient110?@"^`\[waste\]`\s+[0145]$":@"^`\[waste\]`\s+[014]$")
            ||(element?itemGroup!="`element stuff`":!food&&itemGroup is not ("" or "`potion`")&&!(isClient110&&itemGroup=="`plant stuff`")))
            throw new InvalidDataException("Potion is not a supported consumable");
        uint Number(string name,uint fallback,uint maximum=uint.MaxValue)
        {
            var fields=script.Fields.Where(f=>f.Name==name).ToArray();
            if(fields.Length==0)return fallback;
            // Hot parser4097 ->052F161C writes resource+134, and409A
            // ->052F15C9 writes resource+758. Each occurrence overwrites the
            // same scalar before052DECC5 reads the next field. Only these two
            // verified fields use last-write; every occurrence must be valid.
            if(fields.Length>1&&name is not ("cool time" or "cooltime group"))
                throw new InvalidDataException("Ambiguous potion numeric field: "+name);
            uint result=fallback;
            foreach(var field in fields)
                if(!uint.TryParse(field.Value,NumberStyles.None,CultureInfo.InvariantCulture,out result)||result>maximum)
                    throw new InvalidDataException("Invalid potion numeric field: "+name);
            return result;
        }
        LocalPotionRecovery? Recovery(string name)
        {
            if(!script.Fields.Any(f=>f.Name==name))return null;
            var match=Regex.Match(script.Section(name),@"^`([+%])`\s+(\d+(?:\.\d+)?)\s+(\d+)\s+`myself`$");
            if(!match.Success||!decimal.TryParse(match.Groups[2].Value,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out decimal amount)
                ||amount<=0||amount>int.MaxValue||match.Groups[1].Value=="%"&&amount>100
                ||!uint.TryParse(match.Groups[3].Value,out uint duration)||duration>int.MaxValue)
                throw new InvalidDataException("Potion recovery value, duration or target is unsupported");
            return new(match.Groups[1].Value=="%",amount,duration);
        }
        var hp=Recovery("hp recovery");var mp=Recovery("mp recovery");
        if(maps is not null&&raid is null)
        {
            bool health=template.TemplateId<=10092927;
            if((health?mp:hp) is not null||(health?hp:mp) is not {Percent:true,Amount:30 or 50 or 80,DurationMilliseconds:500})
                throw new InvalidDataException("Lost Land potion requires one matching recovery effect");
        }
        (bool Hp,bool Mp,bool Cure)? giftRecovery=isClient110?template.TemplateId switch
        {
            2682621=>(true,true,false),
            10092376 or 490001378=>(true,false,false),
            10092377 or 490001379=>(false,true,false),
            10092380=>(false,false,true),
            _=>null
        }:null;
        bool alchemyRecovery=(giftRecovery.HasValue||template.TemplateId is 2600008 or 2600009 or 2600023 or 2600024 or 2600028
            or 2600253 or 2600254 or 2600257 or 2600553 or 2600554 or 2600559 or 2600560)
            &&script.Section("expert type")=="`[alchemist]`"&&script.Section("stackable type")=="`[waste]` 0";
        if(giftRecovery is {} expectedEffects&&(!alchemyRecovery||itemGroup!="`potion`"||script.Fields.Any(f=>!Allowed.Contains(f.Name))
            ||expectedEffects!=(hp is not null,mp is not null,script.Fields.Any(f=>f.Name=="active status recovery"))))
            throw new InvalidDataException("Alchemist gift requires its complete ordinary self recovery effects");
        LocalPotionNativeApcSummon? summon=null;
        if(script.Fields.Any(f=>f.Name=="summon apc"))
        {
            // Parser052ED3C9 writes five I32s at resource+C64..C74; constructor
            // 03B09802 copies them into instance+920. Ordinary use03B106F9
            // dispatches that complete structure to the native summon callback.
            uint[] fields=GiftResourceScript.Integers(script.Section("summon apc"));
            if(fields.Length!=5||fields[1] is <1 or >100||fields[1]!=fields[2]||fields[4]!=1
                ||script.Section("stackable type")!="`[waste]` 0"
                ||script.Section("expert type")!="`[doll_controller]`"||script.Section("sub type")!="2"
                ||script.Section("usable expired item").Length!=0
                ||template.ResourceExpiration is not null||template.RelativeLifetimeSeconds!=0||template.DailyDeletion
                ||guildDoll is null&&template.WeeklyDeletionDay is not null
                ||Number("cool time",0,int.MaxValue)!=LocalPotionNativeApcSummon.ActiveMilliseconds
                ||Number("cooltime group",uint.MaxValue)!=LocalPotionNativeApcSummon.SharedCooldownGroup)
                throw new InvalidDataException("APC summon requires its fixed-level, fifteen-minute resource contract");
            summon=new(fields[0],(byte)fields[1],fields[3],1);
            if(!summon.SupportsItem(template.TemplateId))
                throw new InvalidDataException("APC summon is not a supported doll product");
        }
        else if(script.Fields.Any(f=>f.Name is "sub type" or "usable expired item" || f.Name=="expert type"&&!alchemyRecovery))
            throw new InvalidDataException("Potion has unsupported profession or expiry-use rules");
        LocalPotionNativeSelfStatChanges? nativeStats=null;
        if(!oculusStat&&script.Fields.Any(f=>f.Name is "stat change" or "/stat change" or "stat change duration"))
        {
            // Parser052ED8F2 -> resource+CE8 -> instance+918. The ordinary
            // use03B10527 self branch03B1362C builds one effect63 per row,
            // passing raw I32->float and the same actor as source and target.
            // Party, special skill properties and unverified labels
            // have their own native branches and are not silently discarded.
            var duration=Regex.Match(script.Section("stat change duration"),@"^(\d+)\s+`myself`$");
            string rows=script.Section("stat change");
            const string row=@"`[+%]`\s+\d+\s+`[^`]+`";
            // 110CN 子类型 4 只接入定值自身增益，保留原生数值和每项属性。
            if(!additive4&&!Regex.IsMatch(stackType,isClient110?@"^`\[waste\]`\s+[01]$":@"^`\[waste\]`\s+0$")
                ||script.Fields.Count(f=>f.Name=="stat change")!=1
                ||!Regex.IsMatch(rows,@"^"+row+@"(?:\s+"+row+@")*$")
                ||!duration.Success||!uint.TryParse(duration.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out uint milliseconds)
                ||milliseconds is 0 or >int.MaxValue)
                throw new InvalidDataException("Potion stat changes require complete finite self ordinary-use effects");
            var changes=ImmutableArray.CreateBuilder<LocalPotionNativeStatChange>();
            foreach(Match match in Regex.Matches(rows,@"`[+%]`\s+(\d+)\s+`([^`]+)`"))
            {
                if(!int.TryParse(match.Groups[1].Value,NumberStyles.None,CultureInfo.InvariantCulture,out int amount)||amount<=0)
                    throw new InvalidDataException("Potion native stat amount is outside positive signed I32");
                var stat=match.Groups[2].Value switch
                {
                    "all activestatus resistance"=>LocalPotionNativeStat.AllActiveStatusResistance,
                    "immune all" when isClient110&&LocalPotionRules.IsShiningGlobe(template.TemplateId)=>LocalPotionNativeStat.ImmuneAll,
                    "fire resistance" when element=>LocalPotionNativeStat.FireResistance,
                    "water resistance" when element=>LocalPotionNativeStat.WaterResistance,
                    "dark resistance" when element=>LocalPotionNativeStat.DarkResistance,
                    "light resistance" when element=>LocalPotionNativeStat.LightResistance,
                    "all elemental resistance" when element=>LocalPotionNativeStat.AllElementalResistance,
                    "physical attack"=>LocalPotionNativeStat.PhysicalAttack,"magical attack"=>LocalPotionNativeStat.MagicalAttack,
                    "hp max"=>LocalPotionNativeStat.HpMaximum,"mp max"=>LocalPotionNativeStat.MpMaximum,
                    "move speed"=>LocalPotionNativeStat.MoveSpeed,"cast speed"=>LocalPotionNativeStat.CastSpeed,
                    "attack speed"=>LocalPotionNativeStat.AttackSpeed,
                    "jump power" when raid is not null=>LocalPotionNativeStat.JumpPower,
                    // Parser05362480 returns native3/2/15/16. Effect63's
                    // vt18 cases040C982A/040CA5A8/040D2875/040D2C63 update
                    // the same local derived-attribute buffer and native timer.
                    "physical defense"=>LocalPotionNativeStat.PhysicalDefense,"magical defense"=>LocalPotionNativeStat.MagicalDefense,
                    "physical critical hit" or "physical critical hit rate"=>LocalPotionNativeStat.PhysicalCriticalHit,
                    "magical critical hit" or "magical critical hit rate"=>LocalPotionNativeStat.MagicalCriticalHit,
                    _=>throw new InvalidDataException("Potion native stat property is unsupported")
                };
                if(changes.Any(c=>c.Stat==stat))throw new InvalidDataException("Potion repeats a native stat property");
                bool percent=match.Value[1]=='%';
                if(percent&&(additive4||food||!isClient110||hp is not {Percent:true}||stat is not (LocalPotionNativeStat.PhysicalAttack or LocalPotionNativeStat.MagicalAttack
                    or LocalPotionNativeStat.PhysicalDefense or LocalPotionNativeStat.MagicalDefense)))
                    throw new InvalidDataException("Unsupported percentage stat");
                changes.Add(new(stat,amount,percent));
            }
            nativeStats=new(milliseconds,changes.ToImmutable());
        }
        uint? statusRecovery=null;
        LocalPotionSpecificStatusRecovery? specificRecovery=null;
        if(script.Fields.Any(f=>f.Name=="active status recovery"))
        {
            // Parser052EE335 -> resource+BE8 -> instance+8E0 -> use03B13FA0.
            // Any18 retains its native exclusions. Single-status03B14A1C
            // builds effectDA, whose040F94E0 callback removes only that index.
            // Repeated blocks, all19, party, other subtypes and negative levels
            // require their own complete contract and remain rejected.
            var cure=Regex.Match(script.Section("active status recovery"),@"^`([^`]+)`\s+(\d+)\s+`myself`$");
            if(!cure.Success||!uint.TryParse(cure.Groups[2].Value,NumberStyles.None,CultureInfo.InvariantCulture,out uint level)
                ||level>int.MaxValue||script.Section("stackable type")!="`[waste]` 0")
                throw new InvalidDataException("Potion abnormal-status recovery requires a verified self ordinary-use contract");
            if(cure.Groups[1].Value=="any")statusRecovery=level;
            else specificRecovery=new(cure.Groups[1].Value switch
            {
                "freeze"=>LocalPotionNativeAbnormalStatus.Freeze,"poison"=>LocalPotionNativeAbnormalStatus.Poison,
                "stun"=>LocalPotionNativeAbnormalStatus.Stun,"blind"=>LocalPotionNativeAbnormalStatus.Blind,
                "stone"=>LocalPotionNativeAbnormalStatus.Stone,"sleep"=>LocalPotionNativeAbnormalStatus.Sleep,
                "burn"=>LocalPotionNativeAbnormalStatus.Burn,"bleeding"=>LocalPotionNativeAbnormalStatus.Bleeding,
                "confuse"=>LocalPotionNativeAbnormalStatus.Confuse,
                _=>throw new InvalidDataException("Potion single abnormal-status recovery type is unsupported")
            },level);
        }
        if(template.TemplateId==8)
        {
            // Factory039E35D0 ->039E71D1 installs the item8-specific vtable.
            // Its use035B5020 grants actor maxHP/maxMP * float0.3 for1000ms.
            // These constants come from code; do not infer missing effects from display text.
            if(script.Section("stackable type")!="`[waste]` 0"||hp is not null||mp is not null||statusRecovery is not null||specificRecovery is not null||nativeStats is not null)
                throw new InvalidDataException("Native built-in potion8 has an incompatible resource effect layout");
            hp=new(true,30,1000){NativeFloatPercent=true,NativeWideMaximum=true};
            mp=new(true,30,1000){NativeFloatPercent=true};
        }
        if(nativePercent)
        {
            // Factory039E3510 passes kind/percent/duration to035B1D10:
            // 1085=(1,30,100),6500=(0,50,100),6501=(1,50,100).
            // Vtable07EE22F8+310 ->035B4BD0 uses fields9E0/9E4/9E8.
            string expectedType=template.TemplateId==1085?"`[waste]` 0":"`[waste]` 1";
            if(script.Section("stackable type")!=expectedType||hp is not null||mp is not null
                ||statusRecovery is not null||specificRecovery is not null||nativeStats is not null)
                throw new InvalidDataException("Native percent potion has an incompatible resource effect layout");
            var recovery=new LocalPotionRecovery(true,template.TemplateId==1085?30:50,100)
                {NativeFloatPercent=true,NativeMultiplyThenScale=true,NativeWideMaximum=template.TemplateId==6500};
            if(template.TemplateId==6500)hp=recovery;else mp=recovery;
        }
        byte minimum=checked((byte)Number("minimum level",1,255)),maximum=checked((byte)Number("maximum level",255,255));
        if(summon is not null&&(hp is not null||mp is not null||statusRecovery is not null||specificRecovery is not null||nativeStats is not null))
            throw new InvalidDataException("APC summon cannot discard additional item effects");
        if(alchemyRecovery&&(nativeStats is not null||hp is null&&mp is null&&statusRecovery is null&&specificRecovery is null))
            throw new InvalidDataException("Alchemy recovery requires an ordinary self recovery effect");
        if(hp is null&&mp is null&&statusRecovery is null&&specificRecovery is null&&nativeStats is null&&oculusStats is null&&summon is null||minimum==0||maximum<minimum||minimum!=template.MinimumLevel)
            throw new InvalidDataException("Potion has no supported effect or its level qualification is inconsistent");
        if(oculusStat&&(minimum!=(oculusStats!.JumpPower!=0?45:1)||maximum!=255
            ||Number("cool time",0,int.MaxValue)!=oculusStats.DurationMilliseconds
            ||!script.Fields.Any(f=>f.Name=="cooltime group")||Number("cooltime group",0)!=10))
            throw new InvalidDataException("Oculus potion level or cooldown qualification is inconsistent");
        var (keepOnRevival,keepOnDungeonReturn)=ParseCooltimeMaintenance(script);
        var potion=new LocalPotionDefinition(template.TemplateId,template.ResourceHash,minimum,maximum,template.UsableJobs,hp,mp,
            Number("cool time",0,int.MaxValue),script.Fields.Any(f=>f.Name=="cooltime group")?Number("cooltime group",0):null)
        {ExcludedDungeons=excluded,Dungeons=dungeons,Client110DungeonOnly=dungeonOnly,
            WeeklyDeletionDay=oculus?(byte)4:raid is not null||guildDoll is not null?template.WeeklyDeletionDay:null,
            NativeSelfStats=oculusStats,AcquisitionTemplate=template,NativeAnyStatusRecoveryLevel=statusRecovery,
            NativeSelfStatusRecovery=specificRecovery,NativeSelfStatChanges=nativeStats,NativeApcSummon=summon,
            KeepCooldownOnRevival=keepOnRevival,KeepCooldownOnDungeonReturn=keepOnDungeonReturn};
        if(!LocalPotionRules.ValidNativeSelfStats(potion)||ilrustrea&&!LocalIlrustreaPotionRule.Matches(potion))
            throw new InvalidDataException("Potion has incomplete or incompatible native self effects");
        return potion;
    }

    private static void RequireDungeonList(GiftResourceScript script,ImmutableHashSet<uint> expected)
    {
        RequireClosedBlock(script,"action usable dungeon");
        var ids=GiftResourceScript.Integers(script.Section("action usable dungeon"));
        if(ids.Length!=expected.Count||!expected.SetEquals(ids))
            throw new InvalidDataException("Potion differs from the resource-authorized map list");
    }

    private static void RequireGuildDoll(GiftResourceScript script,LocalItemTemplate template,LocalGuildDollRule doll)
    {
        RequireClosedBlock(script,"usable job");
        RequireClosedBlock(script,"purchase limit");
        if(script.Fields.GroupBy(f=>f.Name).Any(g=>g.Count()!=1)
            ||script.Fields.Any(f=>f.Name is not ("name" or "explain" or "flavor text" or "grade" or "rarity"
                or "usable job" or "/usable job" or "attach type" or "minimum level" or "weight" or "cool time"
                or "icon" or "field image" or "stackable type" or "move wav" or "stack limit" or "expert type"
                or "sub type" or "cooltime group" or "summon apc" or "weekly delete item" or "need material"
                or "/need material" or "purchase limit" or "/purchase limit" or "action usable condition"))
            ||script.Section("action usable condition")!="`[guildmember]`"
            ||script.Section("purchase limit")!="`character` `weekly` 50"
            ||RequireExchange(script,template.TemplateId) is not [490011648,var count]||count!=doll.Coins
            ||script.Section("summon apc").Length==0
            ||script.Section("stackable type")!="`[waste]` 0"||script.Section("attach type")!="`[trade]`"
            ||script.Section("usable job")!="`[all]`"||script.Section("weekly delete item")!="4"
            ||script.Section("stack limit")!="1000"||template.StackLimit!=1000||template.WeeklyDeletionDay!=4
            ||template.MinimumLevel!=doll.MinimumLevel||template.UsableJobs!=ushort.MaxValue)
            throw new InvalidDataException("Guild doll requires its weekly shop source and membership condition");
    }

    private static uint[] RequireExchange(GiftResourceScript script,uint id)
    {
        RequireClosedBlock(script,"need material");
        return script.NpcMaterialPairs(id);
    }

    private static string PotionCategory(GiftResourceScript script,bool isClient110)
    {
        // 490017171 repeats the complete event marker. Do not merge different categories or partial blocks.
        var fields=script.Fields;
        string? category=null;
        int count=0;
        for(int i=0;i<fields.Count;i++)
        {
            if(fields[i].Name is not ("item category" or "/item category"))continue;
            if(fields[i].Name!="item category"||i+1>=fields.Count
                ||fields[i+1] is not {Name:"/item category",Value:""})
                throw new InvalidDataException("Potion category is not a closed block");
            string value=fields[i].Value;
            if(++count>1&&(!isClient110||count!=2||category!="`event`"||value!=category))
                throw new InvalidDataException("Ambiguous potion category");
            category=value;
            i++;
        }
        return category??"";
    }

    private static void RequireClosedBlock(GiftResourceScript script,string name)
    {
        var fields=script.Fields;
        int at=fields.ToList().FindIndex(f=>f.Name==name);
        if(at<0||fields.Count(f=>f.Name==name)!=1||fields.Count(f=>f.Name=="/"+name)!=1
            ||at+1>=fields.Count||fields[at+1].Name!="/"+name||fields[at+1].Value.Length!=0)
            throw new InvalidDataException("Potion has an open or ambiguous block: "+name);
    }

    private static LocalPotionDefinition? TryParseOwlPotion(LocalItemTemplate template,string definition,GiftResourceScript script,bool isClient110)
    {
        string stackType=script.Section("stackable type").Trim();
        bool isUnlimited=stackType=="`[unlimited waste]` 0";
        bool isSingleUse=stackType=="`[waste]` 0";
        bool knownUnlimited=LocalDungeonOwlSummons.IsUnlimitedOwlItem(template.TemplateId);
        var groupFields=script.Fields.Where(f=>f.Name=="cooltime group").ToArray();
        bool hasOwlGroup=groupFields.Length>0
            &&uint.TryParse(groupFields[^1].Value.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out uint cdGroup)
            &&cdGroup==LocalDungeonOwlSummons.CooldownGroup;
        if(knownUnlimited)
        {
            if(!isUnlimited||!hasOwlGroup)
                throw new InvalidDataException("Owl potion requires its verified unlimited cooldown-group-70 resource");
        }
        else
        {
            if(!hasOwlGroup||!(isUnlimited||isSingleUse))return null;
            if(script.Fields.Any(f=>f.Name is "action type" or "hp recovery" or "mp recovery" or "active status recovery"
                or "stat change" or "summon apc" or "summon npc" or "expert type" or "sub type"))
                return null;
            if(isSingleUse&&script.Section("item group name").Trim().Length!=0)return null;
        }
        if(script.Fields.Any(f=>!Allowed.Contains(f.Name)&&!(isClient110&&Client110ExtraAllowed.Contains(f.Name))))
            throw new InvalidDataException("Owl potion has unsupported extra effects or use permissions");
        foreach(string field in new[]{"impossible contents","item category"})
        {
            int opens=script.Fields.Count(f=>f.Name==field),closes=script.Fields.Count(f=>f.Name=="/"+field);
            if(opens!=closes||opens>1||script.Section("/"+field).Length!=0)
                throw new InvalidDataException("Owl potion metadata block is incomplete or repeated: "+field);
        }
        if(script.Section("impossible contents") is not ("" or "`gift`" or "`ban redeemitem`")
            ||script.Section("item category").Length!=0)
            throw new InvalidDataException("Owl potion has unsupported content or category restrictions");
        if(!isClient110&&script.Fields.Any(f=>f.Name is "expiration date" or "usable period" or "daily delete item" or "weekly delete item"))
        {
            var acquired=LocalPvfGiftItemTemplates.Parse(template.TemplateId,false,definition,template.ResourceHash);
            if(!template.PvfGiftItem||template.ResourceExpiration!=acquired.ResourceExpiration
                ||template.RelativeLifetimeSeconds!=acquired.RelativeLifetimeSeconds||template.DailyDeletion!=acquired.DailyDeletion
                ||template.WeeklyDeletionDay!=acquired.WeeklyDeletionDay)
                throw new InvalidDataException("Owl potion lifetime differs from its complete acquisition template");
        }
        uint ReadScalar(string name,uint fallback,uint maximum=uint.MaxValue)
        {
            var fields=script.Fields.Where(f=>f.Name==name).ToArray();
            if(fields.Length==0)return fallback;
            if(fields.Length>1&&name is not ("cool time" or "cooltime group"))
                throw new InvalidDataException("Ambiguous owl potion numeric field: "+name);
            uint result=fallback;
            foreach(var field in fields)
                if(!uint.TryParse(field.Value.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out result)||result>maximum)
                    throw new InvalidDataException("Invalid owl potion numeric field: "+name);
            return result;
        }
        byte minimum=checked((byte)ReadScalar("minimum level",template.MinimumLevel,255));
        byte maximum=checked((byte)ReadScalar("maximum level",255,255));
        uint coolTime=ReadScalar("cool time",LocalDungeonOwlSummons.DefaultCooldownMilliseconds,int.MaxValue);
        if(minimum==0||maximum<minimum||minimum!=template.MinimumLevel)
            throw new InvalidDataException("Owl potion level qualification is inconsistent");
        var (keepOnRevival,keepOnDungeonReturn)=ParseCooltimeMaintenance(script);
        return new(template.TemplateId,template.ResourceHash,minimum,maximum,template.UsableJobs,null,null,
            coolTime,LocalDungeonOwlSummons.CooldownGroup)
        {
            AcquisitionTemplate=template,
            NativeOwlSummon=true,
            PreserveStack=isUnlimited,
            KeepCooldownOnRevival=keepOnRevival,
            KeepCooldownOnDungeonReturn=keepOnDungeonReturn
        };
    }

    private static LocalPotionDefinition? TryParseElementAttack(LocalItemTemplate template,GiftResourceScript script)
    {
        // PVF writes the waste subtype on the following line, so the raw section is "`[waste]`\n5".
        string kind=Regex.Replace(script.Section("stackable type").Trim(),@"\s+"," ");
        if(kind is not ("`[waste]` 1" or "`[waste]` 4" or "`[waste]` 5")||!script.Fields.Any(f=>f.Name=="element attack posion"))
            return null;
        if(!LocalItemRules.ValidTemplate(template)||template.Kind!=LocalItemKind.Stackable||template.FirstBagSlot!=65)
            throw new InvalidDataException("Element potion requires a valid ordinary consumable template");
        string[] allowed=
        [
            "name","explain","flavor text","grade","rarity","usable job","/usable job","attach type","minimum level",
            "weight","cool time","icon","field image","stackable type","item group name","move wav","stack limit",
            "cooltime group","element attack posion","price","value","icon marks","/icon marks"
        ];
        uint id=template.TemplateId;
        var maps=LocalPotionRules.ShopPotionMaps(id);
        bool lostLand=LocalPotionRules.LostLandElement(id);
        if(script.Fields.Any(f=>f.Name is "icon marks" or "/icon marks"))RequireClosedBlock(script,"icon marks");
        if(maps is not null)RequireDungeonList(script,maps);
        if(lostLand)RequireExchange(script,id);
        if(script.Fields.Any(f=>!allowed.Contains(f.Name)
            &&!(maps is not null&&f.Name is "action usable dungeon" or "/action usable dungeon")
            &&!(lostLand&&f.Name is "need material" or "/need material")))
            throw new InvalidDataException("Element potion has unsupported effects or use conditions");
        string body=Regex.Replace(script.Section("element attack posion").Trim(),@"\s+"," ");
        var effect=Regex.Match(body,@"^`(fire|water|light|dark)` (\d+) (\d+) `(party|myself)` (\d+) (\d+)$");
        if(!effect.Success
            ||!uint.TryParse(effect.Groups[3].Value,NumberStyles.None,CultureInfo.InvariantCulture,out uint duration)
            ||duration==0||duration>int.MaxValue)
            throw new InvalidDataException("Element potion effect grammar is unsupported");
        uint Read(string name,uint fallback,uint max=uint.MaxValue)
        {
            var fields=script.Fields.Where(f=>f.Name==name).ToArray();
            if(fields.Length==0)return fallback;
            if(fields.Length!=1||!uint.TryParse(fields[0].Value.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out uint value)||value>max)
                throw new InvalidDataException("Invalid element potion numeric field: "+name);
            return value;
        }
        byte minimum=checked((byte)Read("minimum level",template.MinimumLevel,255));
        byte maximum=checked((byte)Read("maximum level",255,255));
        if(minimum==0||maximum<minimum||minimum!=template.MinimumLevel)
            throw new InvalidDataException("Element potion level qualification is inconsistent");
        if(!script.Fields.Any(f=>f.Name=="cool time"))
            throw new InvalidDataException("Element potion requires a cool time");
        uint cooldown=Read("cool time",0,int.MaxValue);
        uint? group=script.Fields.Any(f=>f.Name=="cooltime group")?Read("cooltime group",0):null;
        if(maps is not null)
        {
            var expected=id switch
            {
                10092955=>"`fire` 10 60000 `myself` 0 0",10092956=>"`water` 10 60000 `myself` 0 0",
                10092957=>"`dark` 10 60000 `myself` 0 0",10092958=>"`light` 10 60000 `myself` 0 0",
                10146786=>"`dark` 0 60000 `myself` 0 0",10146787=>"`water` 0 60000 `party` 1000 0",
                10146788=>"`fire` 0 60000 `party` 1000 0",10146789=>"`light` 0 60000 `party` 1000 0",
                _=>throw new InvalidDataException("Map-limited item does not have an element effect")
            };
            if(body!=expected||group!=10||cooldown!=(lostLand?60000U:10000U)
                ||kind!=(id switch {10146786=>"`[waste]` 4",10146789=>"`[waste]` 1",_=>"`[waste]` 5"})
                ||script.Section("attach type")!=(lostLand?"`[trade]`":"`[account]`"))
                throw new InvalidDataException("Map-limited element potion differs from its matching effect or cooldown");
        }
        return new(template.TemplateId,template.ResourceHash,minimum,maximum,template.UsableJobs,null,null,cooldown,group)
            {Client110ClientEffect=true,Client110DungeonOnly=true,Dungeons=maps??ImmutableHashSet<uint>.Empty,
                AcquisitionTemplate=maps is null?null:template};
    }

    private static LocalPotionDefinition? TryParseThrowItem(LocalItemTemplate template,GiftResourceScript script)
    {
        string kind=Regex.Replace(script.Section("stackable type").Trim(),@"\s+"," ");
        if(!Regex.IsMatch(kind,@"^`\[throw\]`\s+[123]$"))
            return null;
        if(!LocalItemRules.ValidTemplate(template)||template.Kind!=LocalItemKind.Stackable||template.FirstBagSlot!=65)
            throw new InvalidDataException("Throw item requires a valid ordinary consumable template");
        if(script.Fields.Any(f=>f.Name is "action type" or "summon apc" or "summon npc"))
            throw new InvalidDataException("Throw item has unsupported server-owned action");
        uint Read(string name,uint fallback,uint max=uint.MaxValue)
        {
            var fields=script.Fields.Where(f=>f.Name==name).ToArray();
            if(fields.Length==0)return fallback;
            if(fields.Length>1&&name is not ("cool time" or "cooltime group"))
                throw new InvalidDataException("Ambiguous throw item numeric field: "+name);
            uint result=fallback;
            foreach(var field in fields)
                if(!uint.TryParse(field.Value.Trim(),NumberStyles.None,CultureInfo.InvariantCulture,out result)||result>max)
                    throw new InvalidDataException("Invalid throw item numeric field: "+name);
            return result;
        }
        byte minimum=checked((byte)Math.Max(1u,Read("minimum level",template.MinimumLevel,255)));
        byte maximum=checked((byte)Read("maximum level",255,255));
        if(maximum<minimum||minimum!=template.MinimumLevel)
            throw new InvalidDataException("Throw item level qualification is inconsistent");
        uint cooldown=Read("cool time",0,int.MaxValue);
        uint? group=script.Fields.Any(f=>f.Name=="cooltime group")?Read("cooltime group",0):null;
        bool unlimited=Read("unlimited waste",0,1)==1;
        var (keepOnRevival,keepOnDungeonReturn)=ParseCooltimeMaintenance(script);
        return new(template.TemplateId,template.ResourceHash,minimum,maximum,template.UsableJobs,null,null,cooldown,group)
        {
            Client110ClientEffect=true,
            Client110DungeonOnly=true,
            PreserveStack=unlimited,
            KeepCooldownOnRevival=keepOnRevival,
            KeepCooldownOnDungeonReturn=keepOnDungeonReturn
        };
    }

    internal static (bool KeepOnRevival,bool KeepOnDungeonReturn) ParseCooltimeMaintenance(GiftResourceScript script)
    {
        var fields=script.Fields.Where(f=>f.Name=="cooltime maintenance").ToArray();
        if(fields.Length==0)return (false,false);
        string raw=Regex.Replace(fields[^1].Value.Trim(),@"\s+"," ");
        if(raw.Length==0)return (false,false);
        string[] parts=raw.Split(' ',StringSplitOptions.RemoveEmptyEntries);
        if(parts.Length<2)return (false,false);
        bool rev=int.TryParse(parts[0],NumberStyles.Integer,CultureInfo.InvariantCulture,out int m0)&&m0!=0;
        bool ret=int.TryParse(parts[1],NumberStyles.Integer,CultureInfo.InvariantCulture,out int m1)&&m1!=0;
        return (rev,ret);
    }
}

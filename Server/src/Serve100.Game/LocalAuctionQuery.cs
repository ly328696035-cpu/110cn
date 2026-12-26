using System.Collections.Immutable;

namespace Serve100.Game;

public readonly record struct LocalAuctionOddSelector(byte TypeId,int Minimum);

public sealed record LocalAuctionQuery(byte Subtype,int Offset,ushort Category=0,byte Rarity=8,byte MinimumLevel=0,
    byte MaximumLevel=0,byte MinimumUpgrade=0,byte MaximumUpgrade=31,byte MinimumForge=0,byte MaximumForge=31)
{
    public ImmutableArray<uint> ItemIds {get;init;}=[];
    public ImmutableArray<ushort> OptionKeys {get;init;}=[];
    public bool Client110 {get;init;}
    public byte UpgradeKind {get;init;}=3;
    public bool HasUpgradeKind=>UpgradeKind!=3;
    public byte JobFilter {get;init;}=byte.MaxValue;
    public ImmutableArray<LocalAuctionEpicSelector> EpicSelectors {get;init;}=[];
    public bool HasEpicFilter=>!EpicSelectors.IsDefaultOrEmpty;
    public int TitleSkillId {get;init;}
    public byte TitleJob=>!Client110||Category is <12500 or >12517?byte.MaxValue:
        Category==12500?JobFilter:LocalAuctionTitleOptions.CategoryJob(Category);
    public bool HasTitleFilter=>TitleJob!=byte.MaxValue;
    public int MinimumOddPower {get;init;}
    public ImmutableArray<LocalAuctionOddSelector> OddSelectors {get;init;}=[];
    public ImmutableArray<ImmutableArray<byte>> CompassSelectors {get;init;}=[];
    public bool HasOddFilter=>MinimumOddPower>0||!OddSelectors.IsDefaultOrEmpty;
    public bool HasCompassFilter=>!CompassSelectors.IsDefaultOrEmpty;
    public int MinimumPrice {get;init;}
    public int MaximumPrice {get;init;}=int.MaxValue;
}
public sealed record LocalAuctionSearchItem(byte Rarity,byte Level,ushort Category);
public interface ILocalAuctionCatalog : ILocalAuctionPolicy
{
    void Prepare(IEnumerable<uint> templates);
    LocalAuctionSearchItem? ItemInfo(uint templateId);
    IEnumerable<KeyValuePair<uint,LocalAuctionSearchItem>> SearchItems();
    ImmutableHashSet<byte>? OptionIds(ushort key)=>null;
    ILocalWeiyangOddCatalog? OddCatalog=>null;
    LocalAuctionTitleOptions? TitleOptions=>null;
    LocalAuctionEpicOptions? EpicOptions=>null;
    bool IsRemodel(uint id)=>false;
}
public sealed record LocalAuctionSearchResult(int Total,ImmutableArray<LocalAuctionListingView> Listings);
public sealed record LocalAuctionSearchPlan(LocalAuctionQuery Query,ImmutableArray<uint> TemplateIds,
    ImmutableArray<ImmutableArray<byte>> OptionIds,bool AllTemplates)
{
    public ILocalWeiyangOddCatalog? OddCatalog {get;init;}
    public LocalAuctionTitleOptions? TitleOptions {get;init;}
    public LocalAuctionEpicOptions? EpicOptions {get;init;}
    public Func<uint,bool>? IsRemodel {get;init;}
    // Prepare freezes sorted template IDs after applying name, category, rarity and level.
    // Reuse those IDs for the returned page without rereading the catalog.
    public bool Matches(LocalAuctionListing listing,long now)
        =>(AllTemplates||TemplateIds.BinarySearch(listing.ItemId)>=0)
            &&LocalAuctionQueryRules.MatchesInstance(Query,listing,OptionIds,now,OddCatalog,TitleOptions,EpicOptions,IsRemodel);
}
public sealed record LocalAuctionSearchPage(int Total,ImmutableArray<LocalAuctionListingView> Listings,ImmutableArray<LocalAuctionSale> Sales);
public static class LocalAuctionQueryRules
{
    public const int PageSize=60;
    public static LocalAuctionSearchPlan Prepare(LocalAuctionQuery query,ILocalAuctionCatalog catalog)
    {
        var epicOptions=query.HasEpicFilter?catalog.EpicOptions:null;
        var titles=query.HasTitleFilter?catalog.TitleOptions:null;
        var selectors=Selectors(query,catalog.OptionIds,catalog.OddCatalog,titles,epicOptions);
        var keys=query.ItemIds.ToHashSet();
        if(query.Subtype==1)return new(query,keys.Order().ToImmutableArray(),[],keys.Count==0);
        var candidates=keys.Count>0?keys.Where(id=>catalog.ItemInfo(id) is {} info&&MatchesMetadata(query,info))
            :catalog.SearchItems().Where(pair=>MatchesMetadata(query,pair.Value)).Select(pair=>pair.Key);
        var templates=candidates.Distinct().Order().ToImmutableArray();
        return new(query,templates,selectors,false){OddCatalog=query.MinimumOddPower>0?catalog.OddCatalog:null,TitleOptions=titles,EpicOptions=epicOptions,IsRemodel=query.HasUpgradeKind?catalog.IsRemodel:null};
    }
    private static bool MatchesMetadata(LocalAuctionQuery query,LocalAuctionSearchItem info)
        =>(query.Client110?LocalAuctionCategories.Matches110(query.HasTitleFilter?(ushort)12500:query.Category,info.Category):LocalAuctionCategories.Matches(query.Category,info.Category))
            &&(query.Rarity==8||query.Rarity==info.Rarity)
            &&info.Level>=query.MinimumLevel&&(query.MaximumLevel==0||info.Level<=query.MaximumLevel);
    private static ImmutableArray<ImmutableArray<byte>> Selectors(LocalAuctionQuery query,Func<ushort,ImmutableHashSet<byte>?>? optionIds,
        ILocalWeiyangOddCatalog? oddCatalog,LocalAuctionTitleOptions? titles,LocalAuctionEpicOptions? epicOptions)
    {
        if(query.HasUpgradeKind&&(!query.Client110||query.Subtype!=0||query.UpgradeKind>2||query.HasOddFilter
            ||query.HasCompassFilter||query.HasTitleFilter))throw new InvalidDataException("Invalid auction upgrade type");
        if(query.EpicSelectors.IsDefault||query.HasEpicFilter&&(!query.Client110||query.Subtype!=0
            ||query.HasTitleFilter||query.HasOddFilter||query.HasCompassFilter||query.EpicSelectors.Length>6||epicOptions is null
            ||query.EpicSelectors.Any(s=>s.Mode>2||s.Minimum<0||s.Mode==2&&s.Minimum!=0
                ||(s.OptionId==0?s.Minimum==0:!epicOptions.Values.ContainsKey(s.OptionId)))))
            throw new InvalidDataException("Invalid equipment option selector");
        if(query.TitleSkillId is <0 or >511||query.TitleSkillId!=0&&!query.HasTitleFilter
            ||query.HasTitleFilter&&(query.Subtype!=0||titles is null||query.JobFilter!=byte.MaxValue&&query.JobFilter!=query.TitleJob))
            throw new InvalidDataException("Invalid title skill selector");
        if(query.MinimumOddPower<0||query.OddSelectors.IsDefault||query.CompassSelectors.IsDefault
            ||(query.HasOddFilter||query.HasCompassFilter)&&(!query.Client110||query.Subtype!=0))
            throw new InvalidDataException("Invalid Weiyang auction selector");
        if(query.HasOddFilter)
        {
            bool real=query.Category==60001;
            if(query.Category is <60001 or >60008||query.MinimumOddPower>0&&(real||oddCatalog is null)
                ||query.OddSelectors.Length>4||query.OddSelectors.Any(s=>!LocalWeiyangOddNativeTypes.TryGetKey(s.TypeId,out _)
                    ||(real?s.Minimum is <-128 or >127:s.Minimum is <0 or >255)))
                throw new InvalidDataException("Invalid auction jade selector");
        }
        if(query.HasCompassFilter&&(query.Category is <60010 or >60028||query.CompassSelectors.Length>8
            ||query.CompassSelectors.Any(group=>group.IsDefaultOrEmpty||group.Length>20||group.Contains((byte)0))))
            throw new InvalidDataException("Invalid auction compass selector");
        if(query.JobFilter!=byte.MaxValue&&(!query.Client110||query.Subtype!=0||query.JobFilter>16))
            throw new InvalidDataException("Auction job selector is invalid");
        if(query.Subtype>1||query.Offset<0||query.MinimumPrice<0||query.MaximumPrice<query.MinimumPrice
            ||query.MinimumUpgrade>query.MaximumUpgrade||query.MinimumForge>query.MaximumForge
            ||query.MaximumLevel!=0&&query.MinimumLevel>query.MaximumLevel||query.ItemIds.IsDefault||query.ItemIds.Any(id=>id==0)
            ||query.OptionKeys.IsDefault||query.OptionKeys.Length>3||query.Subtype==1&&!query.OptionKeys.IsEmpty)
            throw new InvalidDataException("Auction search range is invalid");
        return query.OptionKeys.Where(k=>k is not (0 or 30000)).Select(key=>(optionIds?.Invoke(key)
            ??throw new InvalidDataException("Auction search option category is absent from the current resource"))
            .Order().ToImmutableArray()).ToImmutableArray();
    }
    internal static bool MatchesInstance(LocalAuctionQuery query,LocalAuctionListing listing,
        ImmutableArray<ImmutableArray<byte>> selectors,long now,ILocalWeiyangOddCatalog? oddCatalog,LocalAuctionTitleOptions? titles=null,LocalAuctionEpicOptions? epicOptions=null,Func<uint,bool>? isRemodel=null)
    {
        if(listing.Status!=LocalAuctionStatus.Active||listing.Subtype!=query.Subtype
            ||listing.CreatedAt>now||listing.ExpiresAt<=now)return false;
        if(query.Subtype==1)return true;
        if(listing.UnitPrice<query.MinimumPrice||listing.UnitPrice>query.MaximumPrice||listing.Item is not {} item
            ||!query.HasTitleFilter&&query.JobFilter!=byte.MaxValue&&!LocalItemRules.PermitsJob(item.Template,query.JobFilter))return false;
        if(query.HasTitleFilter&&(item.Template.Kind!=LocalItemKind.Equipment||!item.Template.WornSlotIsNative||item.Template.WornSlot!=13
            ||item.Attributes.TitleEnchant is not {} title||titles?.Matches(query,title)!=true))return false;
        if(query.HasEpicFilter&&(item.Template.Kind is not (LocalItemKind.Weapon or LocalItemKind.Equipment)
            ||item.Attributes.Epic110Options is not {} epic||epicOptions?.Matches(query.EpicSelectors,epic)!=true))return false;
        if(query.HasUpgradeKind&&(item.Template.Kind is not (LocalItemKind.Weapon or LocalItemKind.Equipment)
            ||!MatchesUpgrade(query,listing.ItemId,item.Attributes.VisibleAmplificationType,isRemodel)))return false;
        int upgrade=item.Attributes.Reinforcement&31;
        if(upgrade<query.MinimumUpgrade||upgrade>query.MaximumUpgrade
            ||item.Attributes.Forge<query.MinimumForge||item.Attributes.Forge>query.MaximumForge)return false;
        if(query.HasOddFilter&&(item.Template.Kind!=LocalItemKind.WeiyangOdd
            ||item.Template.Weiyang?.NativeSubType!=(query.Category==60001?0:1)
            ||item.Attributes.WeiyangOdd is not {} odd||!MatchesOdd(query,odd,oddCatalog)))return false;
        if(query.HasCompassFilter&&(item.Template.Kind!=LocalItemKind.WeiyangCompass
            ||item.Attributes.WeiyangCompass is not {} compass||!LocalAuctionCompassFilter.Matches(query.CompassSelectors,compass)))return false;
        if(selectors.IsEmpty)return true;
        var actual=LocalAuctionItemRules.MagicOptionIds(item);
        return selectors.All(selector=>actual.Overlaps(selector));
    }
    public static bool MatchesUpgrade(LocalAuctionQuery query,uint template,byte amplification,Func<uint,bool>? isRemodel)
    {
        if(isRemodel is null)throw new InvalidDataException("Auction equipment classification unavailable");
        if(isRemodel(template))return query.UpgradeKind==2;
        return query.UpgradeKind==(amplification!=0?1:0);
    }
    public static bool MatchesOdd(LocalAuctionQuery query,LocalWeiyangOddState odd,ILocalWeiyangOddCatalog? catalog)
    {
        if(!query.OddSelectors.IsEmpty)
        {
            // Each dropdown must be satisfied by its own slot. Spend the lowest
            // qualifying value first so a later stricter bound can still match.
            var options=odd.EnumerateOptions().ToArray();
            int left=options.Length;
            foreach(var selector in query.OddSelectors)
            {
                int best=-1;
                for(int j=0;j<left;j++)
                    if(options[j].TypeId==selector.TypeId&&options[j].Value>=selector.Minimum
                        &&(best<0||options[j].Value<options[best].Value))best=j;
                if(best<0)return false;
                options[best]=options[--left];
            }
        }
        return query.MinimumOddPower==0||MatchesOddPower(query,odd,catalog);
    }
    public static bool MatchesOddPower(LocalAuctionQuery query,LocalWeiyangOddState odd,ILocalWeiyangOddCatalog? catalog)
        =>LocalWeiyangEntryRules.VirtualOddPower(odd,catalog??throw new InvalidDataException("Auction jade catalog is unavailable"))
            >=query.MinimumOddPower;
    public static LocalAuctionSearchResult Search(IEnumerable<LocalAuctionListingView> listings,LocalAuctionQuery query,
        Func<uint,LocalAuctionSearchItem?> metadata,long now,Func<ushort,ImmutableHashSet<byte>?>? optionIds=null,
        ILocalWeiyangOddCatalog? oddCatalog=null,LocalAuctionTitleOptions? titles=null,LocalAuctionEpicOptions? epicOptions=null,Func<uint,bool>? isRemodel=null)
    {
        var selectors=Selectors(query,optionIds,oddCatalog,titles,epicOptions);
        var keys=query.ItemIds.ToHashSet();
        bool Match(LocalAuctionListingView view)
        {
            var listing=view.Listing;
            if(keys.Count>0&&!keys.Contains(listing.ItemId)||!MatchesInstance(query,listing,selectors,now,oddCatalog,titles,epicOptions,isRemodel))return false;
            if(query.Subtype==1)return true;
            var info=metadata(listing.ItemId);
            if(info is null)return false;
            return MatchesMetadata(query,info);
        }
        var selected=listings.Where(Match).OrderBy(v=>v.Listing.UnitPrice).ThenBy(v=>v.Listing.Id).ToArray();
        return new(selected.Length,selected.Skip(query.Offset).Take(PageSize).ToImmutableArray());
    }
}
